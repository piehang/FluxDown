using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FluxDown.Core
{
    public enum NetState
    {
        WaitForCheck = -1,
        WaitForDownload = 0,
        WaitForResponse = 1,
        Get = 2,
        Download = 3,
        Merge = 4,
        Finish = 5,
        Error = 6
    }

    public enum TaskLoadState
    {
        Waiting = 0,
        Loading = 1,
        Finished = 2,
        Failed = 3,
        Aborted = 4
    }

    public struct ChunkSnapshot
    {
        public long Start;
        public long End;
        public long Done;
        public NetState State;
    }

    public sealed class DownloadOptions
    {
        public string Url;
        public string SaveDir;
        public string FileName;
        public bool FileNameLocked;
        public string Referer;
        public string Cookie;
        public string UserAgent;
        public Dictionary<string, string> Headers;
        public int MaxThreadsOverride;
        public string SourceTag = "手动新建"; // "手动新建" | "浏览器直下加速" | "浏览器接管" | "AI Agent" | "CLI 命令"
        public bool OverwriteExisting = true;
        public bool StreamMode; // True when streaming directly into browser's native download via local loopback proxy
    }

    internal sealed class RangeNotSupportedException : Exception
    {
        public RangeNotSupportedException(string msg) : base(msg) { }
    }

    public sealed class NetSource
    {
        public int Id;
        public string Url;
        public int FailCount;
        public volatile bool IsFailed;
        public Exception Ex;
        public NetThread SingleThread;
    }

    public sealed class NetThread
    {
        public int Uuid;
        public NetFile Task;
        public Thread WorkerThread;
        public NetSource Source;
        public NetThread NextThread;
        public long DownloadStart;
        public long DownloadDone;
        public long FlushedDone;
        public string TempPath;
        public volatile NetState State;
        public long InitTimeMs;
        public long FirstByteTimeMs = -1;
        public long LastReceiveTimeMs = -1;
        public long LastProgressTimeMs = -1;
        public long CurrentSpeedBps;
        public volatile bool IsStalledByWatchdog;
        public int WatchdogRestartCount;
        public CancellationTokenSource ActiveCts;
        public HttpResponseMessage ActiveResp;
        public Stream ActiveStream;

        public void AbortNetworkIo()
        {
            var cts = ActiveCts;
            if (cts != null) { try { cts.Cancel(); } catch { } }
            var st = ActiveStream;
            if (st != null) { try { st.Dispose(); } catch { } }
            var rp = ActiveResp;
            if (rp != null) { try { rp.Dispose(); } catch { } }
        }

        private long _winStartMs = -1;
        private long _winBytes;

        public NetThread()
        {
            InitTimeMs = DownloadEngine.GetTimeMs();
            State = NetState.WaitForDownload;
        }

        public void RecordProgress(int bytes, long nowMs)
        {
            if (FirstByteTimeMs < 0) FirstByteTimeMs = nowMs;
            LastProgressTimeMs = nowMs;
            if (_winStartMs < 0) _winStartMs = nowMs;
            _winBytes += bytes;
            long dt = nowMs - _winStartMs;
            if (dt >= 500)
            {
                long inst = (long)Math.Round(_winBytes * 1000.0 / dt);
                long prev = Interlocked.Read(ref CurrentSpeedBps);
                long smoothed = prev <= 0 ? inst : (long)Math.Round(prev * 0.45 + inst * 0.55);
                Interlocked.Exchange(ref CurrentSpeedBps, smoothed);
                _winStartMs = nowMs;
                _winBytes = 0;
            }
        }

        public long GetEffectiveSpeed(long nowMs)
        {
            long prev = Interlocked.Read(ref CurrentSpeedBps);
            long silentMs = LastProgressTimeMs > 0 ? Math.Max(0L, nowMs - LastProgressTimeMs) : (nowMs - InitTimeMs);
            if (_winStartMs > 0 && nowMs > _winStartMs)
            {
                long dt = nowMs - _winStartMs;
                if (dt >= 600)
                {
                    long winRate = (long)Math.Round(_winBytes * 1000.0 / dt);
                    if (prev <= 0) return winRate;
                    return Math.Min(prev, (long)Math.Round(prev * 0.4 + winRate * 0.6));
                }
            }
            if (silentMs >= 1500 && prev > 0)
            {
                // Decay reported speed when socket stops producing bytes
                return (long)Math.Round(prev * (1000.0 / silentMs));
            }
            return prev;
        }

        public bool IsFirstThread
        {
            get { return DownloadStart == 0 && Task.FileSize == -2; }
        }

        public long DownloadEnd
        {
            get
            {
                lock (Task.LockChain)
                {
                    if (NextThread == null)
                        return Task.IsUnknownSize ? 1000000000000L : (Task.FileSize - 1);
                    return NextThread.DownloadStart - 1;
                }
            }
        }

        public long DownloadUndone
        {
            get
            {
                lock (Task.LockChain)
                {
                    long end = NextThread == null
                        ? (Task.IsUnknownSize ? 1000000000000L : Task.FileSize - 1)
                        : (NextThread.DownloadStart - 1);
                    return end - (DownloadStart + DownloadDone) + 1;
                }
            }
        }

        public IEnumerable<NetThread> EnumerateChain()
        {
            NetThread cur = this;
            while (cur != null)
            {
                yield return cur;
                cur = cur.NextThread;
            }
        }
    }

    public sealed class NetFile
    {
        public readonly int Uuid;
        public readonly List<NetSource> Sources = new List<NetSource>();
        public readonly List<NetSource> SourcesOnce = new List<NetSource>();
        public string LocalPath;
        public string LocalName;
        public readonly bool FileNameLocked;
        public readonly string Referer;
        public readonly string Cookie;
        public readonly string UserAgent;
        public readonly Dictionary<string, string> ExtraHeaders;
        public readonly int MaxThreadsOverride;
        public readonly bool StreamMode;
        public readonly ManualResetEventSlim DataAvailableEvent = new ManualResetEventSlim(false);

        public readonly object LockState = new object();
        public readonly object LockChain = new object();
        public readonly object LockSource = new object();

        public volatile NetState State = NetState.WaitForDownload;
        public NetThread Threads;
        public long FileSize = -2;
        public volatile bool IsUnknownSize;
        public volatile bool ForceSingleThread;
        public long DownloadDone;
        public bool Retried;
        public MemoryStream MemoryCache;
        public readonly List<Exception> Errors = new List<Exception>();

        public int ConnectCount;
        public long ConnectTimeMs;
        public int ActiveWorkers;
        public volatile int FrontlineThreadUuid;
        public long PeakSpeedBps;
        public long PeakThreadSpeedBps;
        private int _consecutiveWatchdogKills;
        private int _firstThreadSourceIdx;

        private long _speedLastTimeMs;
        private long _speedLastDone;
        private long _cachedSpeed;

        public Action<NetFile> OnStateChanged;
        public Action<string> OnFileNameUpdated;

        public NetFile(DownloadOptions opts)
        {
            Uuid = DownloadEngine.NextUuid();
            string dir = string.IsNullOrWhiteSpace(opts.SaveDir) ? FluxConfig.DefaultSaveDir : opts.SaveDir;
            dir = dir.Replace('/', '\\').TrimEnd('\\') + "\\";
            string fname = string.IsNullOrWhiteSpace(opts.FileName)
                ? ValidatorsAndUtils.ExtractFileNameFromUrl(opts.Url)
                : ValidatorsAndUtils.SanitizeFileName(opts.FileName);
            if (string.IsNullOrEmpty(fname)) fname = "download.bin";

            LocalPath = opts.OverwriteExisting ? Path.Combine(dir, fname) : ValidatorsAndUtils.MakeUniqueFilePath(dir, fname);
            LocalName = Path.GetFileName(LocalPath);
            FileNameLocked = opts.FileNameLocked;
            Referer = opts.Referer;
            Cookie = opts.Cookie;
            UserAgent = opts.UserAgent;
            ExtraHeaders = opts.Headers != null
                ? new Dictionary<string, string>(opts.Headers, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            MaxThreadsOverride = opts.MaxThreadsOverride;
            StreamMode = opts.StreamMode;
            _speedLastTimeMs = DownloadEngine.GetTimeMs();

            Sources.Add(new NetSource
            {
                Id = 0,
                Url = (opts.Url ?? "").Replace("\r", "").Replace("\n", "").Trim()
            });
        }

        public int EffectiveMaxThreads
        {
            get
            {
                int baseCap = MaxThreadsOverride > 0 ? Math.Min(128, MaxThreadsOverride) : FluxConfig.MaxThreads;
                if (FileSize > 0 && !IsUnknownSize)
                {
                    // Smart thread scaling: avoid flooding tiny files with 64 competing sockets (causes proxy/CDN throttling)
                    int sizeCap = Math.Max(2, (int)Math.Min(128L, (FileSize + 524287L) / 524288L));
                    return Math.Min(baseCap, sizeCap);
                }
                return baseCap;
            }
        }

        public bool IsNoSplit
        {
            get { return IsUnknownSize || ForceSingleThread || (FileSize >= 0 && FileSize < 524288L); }
        }

        public int ActiveThreadCount
        {
            get { return Math.Max(0, Volatile.Read(ref ActiveWorkers)); }
        }

        public long Speed
        {
            get
            {
                if (State >= NetState.Merge) return 0;
                long now = DownloadEngine.GetTimeMs();
                long dt = now - _speedLastTimeMs;
                if (dt > 180)
                {
                    long done = Interlocked.Read(ref DownloadDone);
                    _cachedSpeed = Math.Max(0L, (long)Math.Round((done - _speedLastDone) / (dt / 1000.0)));
                    _speedLastDone = done;
                    _speedLastTimeMs += dt;
                }
                return _cachedSpeed;
            }
        }

        public double Progress
        {
            get
            {
                switch (State)
                {
                    case NetState.WaitForCheck: return 0.0;
                    case NetState.WaitForDownload: return 0.005;
                    case NetState.WaitForResponse: return 0.015;
                    case NetState.Get: return 0.03;
                    case NetState.Download:
                        if (IsUnknownSize || FileSize <= 0) return 0.5;
                        return Math.Max(0.0, Math.Min(0.99, Interlocked.Read(ref DownloadDone) / (double)FileSize));
                    case NetState.Merge: return 0.995;
                    case NetState.Finish:
                    case NetState.Error:
                        return 1.0;
                    default: return 0.0;
                }
            }
        }

        public int ConnectAverageMs
        {
            get
            {
                int c = Volatile.Read(ref ConnectCount);
                return c <= 0 ? -1 : (int)Math.Round(Interlocked.Read(ref ConnectTimeMs) / (double)c);
            }
        }

        public List<ChunkSnapshot> GetChunkSnapshots()
        {
            var res = new List<ChunkSnapshot>();
            lock (LockChain)
            {
                if (Threads == null || FileSize <= 0 || IsUnknownSize) return res;
                foreach (NetThread th in Threads.EnumerateChain())
                {
                    long end = th.NextThread == null ? (FileSize - 1) : (th.NextThread.DownloadStart - 1);
                    res.Add(new ChunkSnapshot
                    {
                        Start = th.DownloadStart,
                        End = end,
                        Done = Interlocked.Read(ref th.DownloadDone),
                        State = th.State
                    });
                }
            }
            return res;
        }

        public bool HasAvailableSource(bool allowOnce = true)
        {
            lock (LockSource)
            {
                if (Sources.Any(s => !s.IsFailed)) return true;
                if (allowOnce && SourcesOnce.Any()) return true;
                return false;
            }
        }

        public NetSource GetSource(int index = 0)
        {
            lock (LockSource)
            {
                if (Sources.Count > 0 && HasAvailableSource(false))
                {
                    if (index < 0 || index >= Sources.Count) index = 0;
                    int n = 0;
                    NetSource c = Sources[index];
                    while (c.IsFailed && n < Sources.Count)
                    {
                        index = (index + 1) % Sources.Count;
                        c = Sources[index];
                        n++;
                    }
                    if (!c.IsFailed) return c;
                }
                if (SourcesOnce.Count > 0) return SourcesOnce[0];
                return null;
            }
        }

        public void GetThreadCounts(out int connecting, out int downloading)
        {
            connecting = 0;
            downloading = 0;
            lock (LockChain)
            {
                if (Threads == null) return;
                foreach (NetThread th in Threads.EnumerateChain())
                {
                    if (th.State < NetState.Download) connecting++;
                    else if (th.State == NetState.Download) downloading++;
                }
            }
        }

        public bool HasErroredUndoneChunk()
        {
            lock (LockChain)
            {
                if (Threads == null) return false;
                foreach (NetThread th in Threads.EnumerateChain())
                {
                    if (th.State == NetState.Error && th.DownloadUndone > 0)
                        return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Tail-Straggler & Dead-Socket Watchdog:
        /// Detects stuck connections, silent sockets, and slow trickle tail chunks ("只剩最后一点要下半天"),
        /// cancels only the straggler while preserving its already-downloaded bytes, and lets ThreadStarterLoop
        /// immediately spawn a fresh fast TCP connection from DownloadStart + DownloadDone.
        /// </summary>
        public void RunWatchdog(long now)
        {
            if (State != NetState.Download || IsNoSplit || FileSize <= 0 || IsUnknownSize)
                return;

            long curSpeed = Speed;
            if (curSpeed > Interlocked.Read(ref PeakSpeedBps))
                Interlocked.Exchange(ref PeakSpeedBps, curSpeed);

            var toKill = new List<NetThread>();
            long totalDone = Interlocked.Read(ref DownloadDone);
            long totalRemaining = Math.Max(0L, FileSize - totalDone);
            int frontUuid = FrontlineThreadUuid;
            int connAvg = ConnectAverageMs;

            lock (LockChain)
            {
                if (Threads == null) return;

                int activeDownloading = 0;
                long maxThreadSpeed = 0;
                foreach (NetThread th in Threads.EnumerateChain())
                {
                    if (th.State == NetState.Download)
                    {
                        activeDownloading++;
                        long sp = th.GetEffectiveSpeed(now);
                        if (sp > maxThreadSpeed) maxThreadSpeed = sp;
                    }
                }
                if (maxThreadSpeed > Interlocked.Read(ref PeakThreadSpeedBps))
                    Interlocked.Exchange(ref PeakThreadSpeedBps, maxThreadSpeed);

                long refThreadSpeed = Math.Max(
                    Interlocked.Read(ref PeakThreadSpeedBps),
                    activeDownloading > 0 ? (curSpeed / activeDownloading) : 0L);

                bool isTailPhase = (totalRemaining <= Math.Max(4 * 1024 * 1024L, FileSize / 10)) || (activeDownloading <= 3);

                foreach (NetThread th in Threads.EnumerateChain())
                {
                    if (th.State >= NetState.Merge || th.IsStalledByWatchdog) continue;
                    if (th.WatchdogRestartCount >= 4) continue;
                    long undone = th.DownloadUndone;
                    if (undone <= 0) continue;

                    bool isFront = (frontUuid > 0 && th.Uuid == frontUuid);

                    // 1. Stuck waiting for HTTP headers/TLS handshake after other threads already connected fast
                    if (th.State < NetState.Download && connAvg > 0)
                    {
                        long connectAge = now - th.InitTimeMs;
                        long connectLimit = isFront
                            ? Math.Max(3000L, Math.Min(7000L, connAvg * 3L))
                            : Math.Max(4500L, Math.Min(10000L, connAvg * 4L));
                        if (connectAge > connectLimit)
                        {
                            toKill.Add(th);
                            continue;
                        }
                    }

                    // 2. Dead / silent TCP stream (0 bytes received for 3.5s at tail / 5.5s normally)
                    if (th.State == NetState.Download)
                    {
                        long lastAct = th.LastProgressTimeMs > 0 ? th.LastProgressTimeMs : th.InitTimeMs;
                        long silentMs = now - lastAct;
                        long silentLimit = (isTailPhase || isFront) ? 3500L : 5500L;
                        if (silentMs > silentLimit)
                        {
                            toKill.Add(th);
                            continue;
                        }

                        // 3. Slow trickle straggler (e.g. throttled CDN flow dripping 5 KB/s on the last chunk)
                        if (th.FirstByteTimeMs > 0 && (now - th.FirstByteTimeMs) >= 2200L && refThreadSpeed >= 204800L)
                        {
                            long effSpeed = th.GetEffectiveSpeed(now);
                            long slowThreshold = Math.Max(49152L, Math.Min(262144L, refThreadSpeed / 5L));
                            if (effSpeed < slowThreshold)
                            {
                                double etaSec = undone / (double)Math.Max(1L, effSpeed);
                                if (isTailPhase || isFront || etaSec >= 5.0)
                                {
                                    toKill.Add(th);
                                }
                            }
                        }
                    }
                }
            }

            foreach (NetThread th in toKill)
            {
                th.IsStalledByWatchdog = true;
                th.AbortNetworkIo();
            }
        }

        /// <summary>
        /// Locates the chunk containing `offset` for real-time sequential streaming into browser downloads.
        /// Returns available flushed bytes ready to read from `tempPath` at `relOffset`.
        /// </summary>
        public bool TryGetStreamReadable(long offset, out string tempPath, out long relOffset, out long availBytes, out bool streamDone, out bool streamFailed)
        {
            tempPath = null;
            relOffset = 0;
            availBytes = 0;
            streamDone = false;
            streamFailed = false;

            if (State == NetState.Error)
            {
                streamFailed = true;
                return false;
            }

            if (!IsUnknownSize && FileSize >= 0 && offset >= FileSize)
            {
                streamDone = true;
                return false;
            }

            lock (LockChain)
            {
                if (Threads == null)
                {
                    if (State == NetState.Finish) streamDone = true;
                    return false;
                }

                NetThread target = null;
                foreach (NetThread th in Threads.EnumerateChain())
                {
                    long end = th.NextThread == null
                        ? (IsUnknownSize ? long.MaxValue - 1 : FileSize - 1)
                        : (th.NextThread.DownloadStart - 1);
                    if (end < th.DownloadStart) continue; // Skip empty placeholder
                    if (offset >= th.DownloadStart && offset <= end)
                    {
                        target = th;
                        break;
                    }
                }

                if (target == null)
                {
                    if (State >= NetState.Merge) streamDone = true;
                    return false;
                }

                FrontlineThreadUuid = target.Uuid;
                long flushed = Interlocked.Read(ref target.FlushedDone);
                long chunkFlushedEnd = target.DownloadStart + flushed;
                availBytes = Math.Max(0L, chunkFlushedEnd - offset);
                tempPath = target.TempPath;
                relOffset = offset - target.DownloadStart;

                if (availBytes <= 0 && IsUnknownSize && State >= NetState.Merge)
                {
                    streamDone = true;
                    return false;
                }
                return availBytes > 0 && !string.IsNullOrEmpty(tempPath);
            }
        }

        public void CompleteStream(bool success)
        {
            if (success)
            {
                CancelActiveWorkerStreams();
                CleanupTempFiles();
                Finish();
            }
            else
            {
                Cancel();
            }
            try { DataAvailableEvent.Set(); } catch { }
        }

        public NetThread TryBeginThread()
        {
            try
            {
                lock (LockSource)
                {
                    if (DownloadEngine.ActiveThreadCount >= FluxConfig.MaxThreads) return null;
                    if (ActiveThreadCount >= EffectiveMaxThreads) return null;
                    if (!HasAvailableSource(true)) return null;
                    if (IsNoSplit && Threads != null && Threads.State != NetState.Error) return null;
                    if (State >= NetState.Merge || State == NetState.WaitForCheck) return null;

                    lock (LockState)
                    {
                        if (State < NetState.WaitForResponse)
                            State = NetState.WaitForResponse;
                    }

                    if (!HasAvailableSource(false))
                    {
                        NetSource once = SourcesOnce.FirstOrDefault();
                        if (!IsNoSplit && once != null && once.SingleThread != null && once.SingleThread.State != NetState.Error)
                            return null;
                        if (Threads == null || Threads.State == NetState.Error)
                        {
                            ResetInternal();
                            State = NetState.Get;
                        }
                    }
                }

                long startPos = 0;
                NetSource selectedSource = null;
                NetThread newThread = null;
                NetThread replaceInPlaceNode = null;
                NetThread replaceInPlacePrev = null;
                int inheritedRestarts = 0;
                Thread sysThread = null;

                lock (LockChain)
                {
                    if (Threads == null)
                    {
                        startPos = 0;
                        selectedSource = GetSource(_firstThreadSourceIdx);
                        if (selectedSource != null) _firstThreadSourceIdx = selectedSource.Id + 1;
                    }
                    else
                    {
                        if (IsNoSplit) return null;

                        bool resumedErrored = false;
                        NetThread prevIter = null;
                        foreach (NetThread th in Threads.EnumerateChain())
                        {
                            if (th.State == NetState.Error && th.DownloadUndone > 0)
                            {
                                long done = Interlocked.Read(ref th.DownloadDone);
                                startPos = th.DownloadStart + done;
                                selectedSource = GetSource(th.Source != null ? th.Source.Id + 1 : 0);
                                if (done == 0)
                                {
                                    // Replace zero-byte failed node in-place to keep the chain spotless
                                    replaceInPlaceNode = th;
                                    replaceInPlacePrev = prevIter;
                                    inheritedRestarts = th.IsStalledByWatchdog ? (th.WatchdogRestartCount + 1) : th.WatchdogRestartCount;
                                }
                                else
                                {
                                    // Progress was made before watchdog/error, reset restart counter for the remaining tail
                                    inheritedRestarts = th.IsStalledByWatchdog ? 1 : 0;
                                }
                                resumedErrored = true;
                                break;
                            }
                            prevIter = th;
                        }

                        if (!resumedErrored)
                        {
                            if (FileSize <= 0 || IsUnknownSize) return null;
                            NetSource checkSrc = GetSource(0);
                            if (checkSrc == null) return null;

                            long totalRemaining = Math.Max(0L, FileSize - Interlocked.Read(ref DownloadDone));
                            bool isTailPhase = (totalRemaining <= 4 * 1024 * 1024L) || (ActiveThreadCount <= 4) || StreamMode;
                            long stealThreshold = isTailPhase ? 65536L : 262144L; // 64 KB at tail/stream, 256 KB normally

                            int frontUuid = FrontlineThreadUuid;
                            long frontStart = 0;
                            if (StreamMode && frontUuid > 0)
                            {
                                foreach (NetThread t in Threads.EnumerateChain())
                                    if (t.Uuid == frontUuid) { frontStart = t.DownloadStart; break; }
                            }

                            NetThread bestTarget = null;
                            double bestScore = 0;
                            long bestUndone = 0;
                            foreach (NetThread th in Threads.EnumerateChain())
                            {
                                if (th.State == NetState.Finish || th.State == NetState.Error) continue;
                                long undone = th.DownloadUndone;
                                if (undone < stealThreshold) continue;

                                double weight = 1.0;
                                if (StreamMode)
                                {
                                    if (th.Uuid == frontUuid) weight = 2.5;
                                    else if (th.DownloadStart <= frontStart + 4 * 1024 * 1024L) weight = 1.5;
                                }
                                double score = undone * weight;
                                if (score > bestScore)
                                {
                                    bestScore = score;
                                    bestTarget = th;
                                    bestUndone = undone;
                                }
                            }

                            if (bestTarget == null || bestUndone < stealThreshold)
                                return null;

                            long end = bestTarget.DownloadEnd;
                            // Symmetric 50% halving converges faster than 40%
                            long stealBytes = bestUndone / 2;
                            startPos = end - stealBytes + 1;
                            // Align to 4 KB boundary when safe
                            long aligned = (startPos / 4096L) * 4096L;
                            if (aligned > bestTarget.DownloadStart + Interlocked.Read(ref bestTarget.DownloadDone) && aligned <= end)
                                startPos = aligned;

                            if (startPos <= bestTarget.DownloadStart + Interlocked.Read(ref bestTarget.DownloadDone))
                                return null;
                            selectedSource = checkSrc;
                        }
                    }

                    if (selectedSource == null || startPos < 0) return null;
                    if (FileSize >= 0 && !IsUnknownSize && startPos >= FileSize) return null;

                    int thUuid = DownloadEngine.NextUuid();
                    sysThread = new Thread(WorkerEntry)
                    {
                        IsBackground = true,
                        Priority = ThreadPriority.BelowNormal,
                        Name = string.Format("FluxWorker {0}/{1}", Uuid, thUuid)
                    };

                    newThread = new NetThread
                    {
                        Uuid = thUuid,
                        DownloadStart = startPos,
                        WorkerThread = sysThread,
                        Source = selectedSource,
                        Task = this,
                        State = NetState.WaitForDownload,
                        WatchdogRestartCount = inheritedRestarts
                    };

                    if (replaceInPlaceNode != null)
                    {
                        newThread.NextThread = replaceInPlaceNode.NextThread;
                        if (replaceInPlacePrev == null)
                            Threads = newThread;
                        else
                            replaceInPlacePrev.NextThread = newThread;
                        replaceInPlaceNode.NextThread = null;
                    }
                    else if (newThread.IsFirstThread || Threads == null)
                    {
                        Threads = newThread;
                    }
                    else
                    {
                        NetThread node = Threads;
                        while (node.NextThread != null && node.DownloadEnd <= startPos)
                            node = node.NextThread;
                        newThread.NextThread = node.NextThread;
                        node.NextThread = newThread;
                    }
                }

                Interlocked.Increment(ref DownloadEngine.NetTaskThreadCount);
                Interlocked.Increment(ref ActiveWorkers);

                lock (LockSource)
                {
                    if (!HasAvailableSource(false) && SourcesOnce.Count > 0)
                        SourcesOnce[0].SingleThread = newThread;
                }

                sysThread.Start(newThread);
                return newThread;
            }
            catch (Exception ex)
            {
                Fail(new Exception("启动分片工作线程失败（" + LocalName + "）", ex));
                return null;
            }
        }

        private void WorkerEntry(object stateObj)
        {
            NetThread th = (NetThread)stateObj;
            HttpRequestMessage req = null;
            HttpResponseMessage resp = null;
            Stream httpStream = null;
            Stream fileStream = null;
            CancellationTokenSource cts = null;
            bool openedTempFile = false;

            try
            {
                int timeoutMs = Math.Min(Math.Max(ConnectAverageMs, 15000) * (1 + th.Source.FailCount), 30000);
                th.State = NetState.WaitForResponse;

                lock (LockSource)
                {
                    if (SourcesOnce.Contains(th.Source) && th != th.Source.SingleThread)
                    {
                        th.State = NetState.Error;
                        return;
                    }
                }

                req = new HttpRequestMessage(HttpMethod.Get, th.Source.Url);
                ApplyHeaders(req, th.Source.Url);

                if (!th.IsFirstThread && th.DownloadStart > 0)
                    req.Headers.Range = new RangeHeaderValue(th.DownloadStart, null);

                cts = new CancellationTokenSource(timeoutMs);
                th.ActiveCts = cts;

                try
                {
                    resp = DownloadEngine.HttpClient
                        .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                        .GetAwaiter().GetResult();
                    th.ActiveResp = resp;
                }
                catch (OperationCanceledException oce)
                {
                    if (State >= NetState.Merge) { th.State = NetState.Error; return; }
                    throw new TimeoutException("连接超时（" + timeoutMs + "ms）", oce);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    int code = (int)resp.StatusCode;
                    throw new Exception(string.Format("HTTP 错误码 {0} ({1})", code, resp.StatusCode));
                }

                if (State == NetState.Error)
                {
                    th.State = NetState.Error;
                    return;
                }

                // Auto-detect server Content-Disposition filename on Thread 0 if not locked by caller
                if (th.IsFirstThread && !FileNameLocked)
                {
                    TryUpdateFileNameFromResponse(resp);
                }

                long contentLen = resp.Content.Headers.ContentLength ?? -1L;

                if (contentLen < 0)
                {
                    if (FileSize > 1)
                    {
                        if (th.DownloadStart > 0)
                            throw new RangeNotSupportedException("服务器未返回分段 Content-Length");
                    }
                    else
                    {
                        FileSize = -1;
                        IsUnknownSize = true;
                    }
                }
                else if (th.IsFirstThread)
                {
                    FileSize = contentLen;
                    IsUnknownSize = false;
                    CheckDiskFreeSpace(contentLen);
                }
                else
                {
                    if (FileSize < 0)
                        throw new Exception("首线程尚未完成文件大小探测");

                    if (th.DownloadStart > 0)
                    {
                        long expected = FileSize - th.DownloadStart;
                        if (resp.StatusCode != HttpStatusCode.PartialContent || contentLen != expected)
                        {
                            throw new RangeNotSupportedException(string.Format(
                                "源服务器不支持 Range 分段（请求起始 {0}，返回状态 {1}）",
                                th.DownloadStart, (int)resp.StatusCode));
                        }
                    }
                }

                th.State = NetState.Get;
                lock (LockState)
                {
                    if (State < NetState.Get) State = NetState.Get;
                }
                if (StreamMode) DataAvailableEvent.Set();

                bool noSplitMode = !StreamMode && (IsUnknownSize || (FileSize >= 0 && FileSize < 524288L));
                if (noSplitMode && th.DownloadStart == 0)
                {
                    th.TempPath = null;
                    MemoryCache = new MemoryStream(FileSize > 0 ? (int)FileSize : 65536);
                    fileStream = MemoryCache;
                }
                else
                {
                    Directory.CreateDirectory(DownloadEngine.TempDownloadDir);
                    th.TempPath = Path.Combine(
                        DownloadEngine.TempDownloadDir,
                        string.Format("{0}_{1}_{2}.tmp", Uuid, th.Uuid, DownloadEngine.NextRandom(100000, 999999)));
                    int fsBuf = StreamMode ? 8192 : 65536;
                    fileStream = new FileStream(th.TempPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, fsBuf);
                    openedTempFile = true;
                }

                cts.Dispose();
                cts = new CancellationTokenSource();
                th.ActiveCts = cts;

                httpStream = resp.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
                th.ActiveStream = httpStream;
                byte[] buffer = new byte[32768];
                int readTimeoutMs = Math.Min(timeoutMs, 12000);

                while (State < NetState.Merge && !DownloadEngine.IsShuttingDown && !th.IsStalledByWatchdog)
                {
                    if (!IsUnknownSize && th.DownloadUndone <= 0)
                        break;
                    if (th.Source.IsFailed && th.Source.SingleThread != th)
                        break;

                    int bytesRead = ReadWithTimeout(httpStream, resp, buffer, 0, buffer.Length, readTimeoutMs, cts);
                    if (bytesRead <= 0)
                        break;

                    long speedLimit = FluxConfig.GetSpeedLimitBytesPerSec();
                    while (speedLimit > 0 && Interlocked.Read(ref DownloadEngine.NetTaskSpeedLimitLeft) <= 0 && State < NetState.Merge)
                    {
                        Thread.Sleep(16);
                        speedLimit = FluxConfig.GetSpeedLimitBytesPerSec();
                    }

                    int toWrite;
                    lock (LockChain)
                    {
                        if (IsUnknownSize)
                        {
                            toWrite = bytesRead;
                        }
                        else
                        {
                            long end = th.NextThread == null ? (FileSize - 1) : (th.NextThread.DownloadStart - 1);
                            long undone = end - (th.DownloadStart + th.DownloadDone) + 1;
                            toWrite = (int)Math.Max(0L, Math.Min((long)bytesRead, undone));
                        }
                        if (toWrite > 0) th.DownloadDone += toWrite;
                    }

                    if (speedLimit > 0 && toWrite > 0)
                        Interlocked.Add(ref DownloadEngine.NetTaskSpeedLimitLeft, -toWrite);

                    long now = DownloadEngine.GetTimeMs();
                    long elapsed = th.LastReceiveTimeMs > 0 ? (now - th.LastReceiveTimeMs) : 1L;

                    if (toWrite > 0)
                    {
                        if (th.State < NetState.Download)
                        {
                            th.State = NetState.Download;
                            lock (LockState) { if (State < NetState.Download) State = NetState.Download; }
                            Interlocked.Increment(ref ConnectCount);
                            Interlocked.Add(ref ConnectTimeMs, Math.Max(1L, now - th.InitTimeMs));
                            NotifyStateChanged();
                        }

                        th.Source.FailCount = 0;
                        Interlocked.Exchange(ref _consecutiveWatchdogKills, 0);
                        th.RecordProgress(toWrite, now);
                        Interlocked.Add(ref DownloadEngine.GlobalDownloadDone, toWrite);
                        Interlocked.Add(ref DownloadDone, toWrite);
                        fileStream.Write(buffer, 0, toWrite);
                        if (StreamMode)
                        {
                            fileStream.Flush();
                            Interlocked.Add(ref th.FlushedDone, toWrite);
                            DataAvailableEvent.Set();
                        }

                        if (!IsUnknownSize && th.DownloadUndone <= 0)
                        {
                            th.LastReceiveTimeMs = now;
                            break;
                        }

                        th.LastReceiveTimeMs = now;
                    }
                    else
                    {
                        if (!IsUnknownSize && th.DownloadUndone <= 0) break;
                        if (th.LastReceiveTimeMs > 0 && elapsed > readTimeoutMs)
                            throw new TimeoutException("数据流读取停滞超时");
                    }
                }

                if (th.IsStalledByWatchdog)
                {
                    throw new TimeoutException("尾部慢速/卡顿分片已被看门狗主动切换新连接");
                }

                if (State == NetState.Error ||
                    (th.Source.IsFailed && th.Source.SingleThread != th) ||
                    (!IsUnknownSize && th.DownloadUndone > 0))
                {
                    if (!IsUnknownSize && th.DownloadUndone > 0 && State < NetState.Merge && !th.Source.IsFailed)
                        throw new EndOfStreamException("远端流提前断开，待重连续传");
                    th.State = NetState.Error;
                }
                else
                {
                    th.State = NetState.Finish;
                }
            }
            catch (Exception ex)
            {
                if (State < NetState.Merge && !DownloadEngine.IsShuttingDown)
                    SourceFail(th, ex);
                else
                    th.State = NetState.Error;
            }
            finally
            {
                th.ActiveCts = null;
                th.ActiveStream = null;
                th.ActiveResp = null;
                if (req != null) try { req.Dispose(); } catch { }
                if (resp != null) try { resp.Dispose(); } catch { }
                if (httpStream != null) try { httpStream.Dispose(); } catch { }
                if (cts != null) try { cts.Dispose(); } catch { }
                if (openedTempFile && fileStream != null)
                {
                    try
                    {
                        fileStream.Flush();
                        if (StreamMode)
                            Interlocked.Exchange(ref th.FlushedDone, Interlocked.Read(ref th.DownloadDone));
                        fileStream.Dispose();
                    }
                    catch { }
                }
                if (StreamMode) DataAvailableEvent.Set();

                Interlocked.Decrement(ref DownloadEngine.NetTaskThreadCount);
                int remainingWorkers = Interlocked.Decrement(ref ActiveWorkers);

                bool allBytesDone = (FileSize >= 0 && Interlocked.Read(ref DownloadDone) >= FileSize) ||
                                    (FileSize == -1 && IsUnknownSize && Interlocked.Read(ref DownloadDone) > 0 && th.State == NetState.Finish);

                if (allBytesDone && State < NetState.Merge && th.State != NetState.Error)
                {
                    // Immediately cancel any surplus/connecting threads so merge starts without delay
                    CancelActiveWorkerStreams();
                    if (StreamMode)
                    {
                        lock (LockState)
                        {
                            if (State < NetState.Merge) State = NetState.Merge;
                        }
                        DataAvailableEvent.Set();
                    }
                    else
                    {
                        int spin = 0;
                        while (Volatile.Read(ref ActiveWorkers) > 0 && spin < 50)
                        {
                            Thread.Sleep(20);
                            spin++;
                        }
                        Merge(th);
                    }
                }
                else if (remainingWorkers == 0 && State < NetState.Merge && !HasAvailableSource(true))
                {
                    Fail(th.Source != null ? th.Source.Ex : null);
                }
            }
        }

        private void TryUpdateFileNameFromResponse(HttpResponseMessage resp)
        {
            try
            {
                string detected = null;
                IEnumerable<string> cdValues;
                if (resp.Content != null && resp.Content.Headers.TryGetValues("Content-Disposition", out cdValues))
                {
                    foreach (string v in cdValues)
                    {
                        detected = ValidatorsAndUtils.ExtractFileNameFromContentDisposition(v);
                        if (!string.IsNullOrEmpty(detected)) break;
                    }
                }
                if (string.IsNullOrEmpty(detected) && LocalName == "download.bin" &&
                    resp.RequestMessage != null && resp.RequestMessage.RequestUri != null)
                {
                    string fromRedirect = ValidatorsAndUtils.ExtractFileNameFromUrl(resp.RequestMessage.RequestUri.ToString());
                    if (!string.IsNullOrEmpty(fromRedirect) && fromRedirect != "download.bin")
                        detected = fromRedirect;
                }

                if (!string.IsNullOrEmpty(detected) && !string.Equals(detected, LocalName, StringComparison.OrdinalIgnoreCase))
                {
                    string dir = Path.GetDirectoryName(LocalPath) ?? FluxConfig.DefaultSaveDir;
                    LocalPath = Path.Combine(dir, detected);
                    LocalName = detected;
                    var cb = OnFileNameUpdated;
                    if (cb != null) cb(detected);
                }
            }
            catch { }
        }

        private void ApplyHeaders(HttpRequestMessage req, string url)
        {
            string lower = (url ?? "").ToLowerInvariant();
            string ua = !string.IsNullOrWhiteSpace(UserAgent) ? UserAgent : FluxConfig.CustomUserAgent;
            if (lower.Contains("baidupcs.com") || lower.Contains("baidu.com"))
                ua = "LogStatistic";

            req.Headers.TryAddWithoutValidation("User-Agent", ua);
            if (!string.IsNullOrWhiteSpace(Referer))
                req.Headers.TryAddWithoutValidation("Referer", Referer);
            if (!string.IsNullOrWhiteSpace(Cookie))
                req.Headers.TryAddWithoutValidation("Cookie", Cookie);

            foreach (var kv in ExtraHeaders)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                    req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
            }
        }

        private static int ReadWithTimeout(Stream stream, HttpResponseMessage resp, byte[] buffer, int offset, int count, int timeoutMs, CancellationTokenSource parentCts)
        {
            // NOTE: On .NET Framework 4.8, ConnectStream.ReadAsync ignores CancellationToken once blocked!
            // Disposing the stream/response on timeout or cancellation aborts the underlying socket immediately.
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(parentCts.Token))
            using (timeoutCts.Token.Register(() =>
            {
                try { stream.Dispose(); } catch { }
                try { if (resp != null) resp.Dispose(); } catch { }
            }))
            {
                timeoutCts.CancelAfter(timeoutMs);
                try
                {
                    Task<int> readTask = stream.ReadAsync(buffer, offset, count, timeoutCts.Token);
                    Task completed = Task.WhenAny(readTask, Task.Delay(timeoutMs + 250, timeoutCts.Token)).GetAwaiter().GetResult();
                    if (completed == readTask)
                        return readTask.GetAwaiter().GetResult();
                    try { stream.Dispose(); } catch { }
                    try { if (resp != null) resp.Dispose(); } catch { }
                    throw new TimeoutException("读取网络数据流超时（" + timeoutMs + "ms）");
                }
                catch (OperationCanceledException oce)
                {
                    if (parentCts.IsCancellationRequested) throw;
                    throw new TimeoutException("读取网络数据流超时（" + timeoutMs + "ms）", oce);
                }
                catch (ObjectDisposedException ode)
                {
                    if (parentCts.IsCancellationRequested) throw new OperationCanceledException("网络流已主动中止", ode);
                    throw new TimeoutException("读取网络数据流超时（" + timeoutMs + "ms）", ode);
                }
                catch (IOException ioe)
                {
                    if (timeoutCts.IsCancellationRequested)
                    {
                        if (parentCts.IsCancellationRequested) throw new OperationCanceledException("网络流已主动中止", ioe);
                        throw new TimeoutException("读取网络数据流超时（" + timeoutMs + "ms）", ioe);
                    }
                    throw;
                }
            }
        }

        private void CheckDiskFreeSpace(long contentLength)
        {
            if (contentLength <= 52428800L) return;
            try
            {
                string tempRoot = Path.GetPathRoot(DownloadEngine.TempDownloadDir) ?? "";
                string targetRoot = Path.GetPathRoot(LocalPath) ?? "";
                foreach (DriveInfo drive in DriveInfo.GetDrives())
                {
                    if (!drive.IsReady) continue;
                    double required = 0;
                    if (string.Equals(drive.Name, tempRoot, StringComparison.OrdinalIgnoreCase))
                        required += contentLength * 1.05;
                    if (string.Equals(drive.Name, targetRoot, StringComparison.OrdinalIgnoreCase))
                        required += contentLength + 5242880L;
                    if (required > 0 && drive.AvailableFreeSpace < required)
                    {
                        throw new IOException(string.Format(
                            "{0} 盘剩余空间不足（需 {1}，仅剩 {2}）",
                            drive.Name.TrimEnd('\\'),
                            ValidatorsAndUtils.FormatBytes((long)required),
                            ValidatorsAndUtils.FormatBytes(drive.AvailableFreeSpace)));
                    }
                }
            }
            catch (IOException) { throw; }
            catch { }
        }

        private void SourceFail(NetThread th, Exception ex, bool forceDisable = false)
        {
            th.State = NetState.Error;

            // Watchdog-triggered slow/stalled straggler kill: do NOT penalize the healthy NetSource!
            if (th.IsStalledByWatchdog && !forceDisable)
            {
                int wKills = Interlocked.Increment(ref _consecutiveWatchdogKills);
                if (wKills <= 24)
                    return;
            }

            int fails = Interlocked.Increment(ref th.Source.FailCount);
            th.Source.Ex = ex;

            string msg = ex.Message ?? "";
            bool isRangeIssue = (ex is RangeNotSupportedException) || msg.Contains("416");

            // Unlink zero-byte secondary Range thread so preceding thread expands seamlessly without interrupting Thread 0
            if (th.DownloadStart > 0 && Interlocked.Read(ref th.DownloadDone) == 0 &&
                (isRangeIssue || msg.Contains("429") || msg.Contains("403")))
            {
                bool unlinked = false;
                lock (LockChain)
                {
                    if (Threads != null && Threads != th && Threads.State != NetState.Error)
                    {
                        NetThread prev = Threads;
                        while (prev != null && prev.NextThread != th)
                            prev = prev.NextThread;
                        if (prev != null)
                        {
                            prev.NextThread = th.NextThread;
                            th.NextThread = null;
                            unlinked = true;
                        }
                    }
                }
                if (unlinked)
                {
                    if (isRangeIssue) ForceSingleThread = true;
                    return;
                }
            }

            int threadLimit = EffectiveMaxThreads;
            bool shouldDisable = forceDisable ||
                                 isRangeIssue ||
                                 msg.Contains("502") ||
                                 msg.Contains("404") ||
                                 msg.Contains("空间不足") ||
                                 msg.Contains("403") ||
                                 msg.Contains("429") ||
                                 (fails >= Math.Max(5, Math.Min(30, threadLimit)) && Interlocked.Read(ref DownloadDone) < 1) ||
                                 (fails > threadLimit + 2);

            if (!shouldDisable)
            {
                if (FileSize == -2) ResetInternal();
                return;
            }

            bool newlyDisabled = false;
            lock (LockSource)
            {
                if (!th.Source.IsFailed || th.Source.SingleThread == th)
                {
                    newlyDisabled = true;
                    th.Source.IsFailed = true;
                }
                SourcesOnce.Remove(th.Source);
            }

            if (!newlyDisabled) return;
            if (msg.Contains("空间不足")) { Fail(ex); return; }
            if (HasAvailableSource(true) && !forceDisable) return;

            if (!Retried && !msg.Contains("404") && !msg.Contains("403"))
            {
                Retried = true;
                ForceSingleThread = true;
                lock (LockSource)
                {
                    SourcesOnce.Clear();
                    foreach (NetSource s in Sources)
                    {
                        s.IsFailed = true;
                        SourcesOnce.Add(s);
                    }
                }
                CancelActiveWorkerStreams();
                ResetInternal();
                lock (LockState)
                {
                    if (State < NetState.Finish) State = NetState.WaitForDownload;
                }
                return;
            }

            Fail(ex);
        }

        private void Merge(NetThread triggerThread)
        {
            lock (LockState)
            {
                if (State >= NetState.Merge) return;
                State = NetState.Merge;
            }
            NotifyStateChanged();

            int attempt = 0;
            while (true)
            {
                try
                {
                    string parentDir = Path.GetDirectoryName(LocalPath);
                    if (!string.IsNullOrEmpty(parentDir))
                        Directory.CreateDirectory(parentDir);

                    if (File.Exists(LocalPath))
                        File.Delete(LocalPath);

                    lock (LockChain)
                    {
                        if (MemoryCache != null && (Threads == null || Threads.TempPath == null))
                        {
                            using (var outFs = new FileStream(LocalPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                            {
                                MemoryCache.Position = 0;
                                MemoryCache.CopyTo(outFs);
                            }
                        }
                        else if (Threads != null && Threads.NextThread == null &&
                                 Interlocked.Read(ref Threads.DownloadDone) == Interlocked.Read(ref DownloadDone) &&
                                 !string.IsNullOrEmpty(Threads.TempPath) && File.Exists(Threads.TempPath))
                        {
                            File.Copy(Threads.TempPath, LocalPath, true);
                        }
                        else if (Threads != null)
                        {
                            byte[] copyBuf = new byte[81920];
                            using (var outFs = new FileStream(LocalPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920))
                            {
                                foreach (NetThread chunk in Threads.EnumerateChain())
                                {
                                    long remaining = Interlocked.Read(ref chunk.DownloadDone);
                                    if (remaining <= 0 || string.IsNullOrEmpty(chunk.TempPath))
                                        continue;
                                    using (var inFs = new FileStream(chunk.TempPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920))
                                    {
                                        while (remaining > 0)
                                        {
                                            int toRead = (int)Math.Min((long)copyBuf.Length, remaining);
                                            int n = inFs.Read(copyBuf, 0, toRead);
                                            if (n <= 0)
                                                throw new IOException("分片缓存不完整");
                                            outFs.Write(copyBuf, 0, n);
                                            remaining -= n;
                                        }
                                    }
                                }
                            }
                        }
                    }

                    if (!IsUnknownSize && FileSize >= 0)
                    {
                        long actualLen = new FileInfo(LocalPath).Length;
                        if (actualLen != FileSize)
                            throw new IOException(string.Format("合并校验长度不一致（预期 {0}，实际 {1}）", FileSize, actualLen));
                    }

                    CleanupTempFiles();
                    if (MemoryCache != null) { try { MemoryCache.Dispose(); } catch { } MemoryCache = null; }
                    Finish();
                    return;
                }
                catch (Exception ex)
                {
                    attempt++;
                    if (State > NetState.Merge) return;
                    if (attempt < 3) { Thread.Sleep(400 * attempt); continue; }
                    try { if (File.Exists(LocalPath)) File.Delete(LocalPath); } catch { }
                    if (MemoryCache != null) { try { MemoryCache.Dispose(); } catch { } MemoryCache = null; }
                    SourceFail(triggerThread, ex, true);
                    return;
                }
            }
        }

        private void Finish()
        {
            lock (LockState)
            {
                if (State >= NetState.Finish) return;
                State = NetState.Finish;
            }
            Interlocked.Decrement(ref DownloadEngine.FileRemain);
            NotifyStateChanged();
        }

        public void Fail(Exception ex)
        {
            lock (LockState)
            {
                if (State >= NetState.Finish) return;
                if (ex != null) Errors.Add(ex);
                State = NetState.Error;
            }
            CancelInternal();
            NotifyStateChanged();
        }

        public void Cancel()
        {
            lock (LockState)
            {
                if (State >= NetState.Finish) return;
                State = NetState.Error;
            }
            CancelInternal();
            NotifyStateChanged();
        }

        private void CancelInternal()
        {
            CancelActiveWorkerStreams();
            try { DataAvailableEvent.Set(); } catch { }
            CleanupTempFiles();
            ResetInternal();
            Interlocked.Decrement(ref DownloadEngine.FileRemain);
        }

        private void CancelActiveWorkerStreams()
        {
            lock (LockChain)
            {
                if (Threads == null) return;
                foreach (NetThread th in Threads.EnumerateChain())
                {
                    th.AbortNetworkIo();
                }
            }
        }

        private void CleanupTempFiles()
        {
            lock (LockChain)
            {
                if (Threads == null) return;
                foreach (NetThread th in Threads.EnumerateChain())
                {
                    if (!string.IsNullOrEmpty(th.TempPath))
                        try { if (File.Exists(th.TempPath)) File.Delete(th.TempPath); } catch { }
                }
            }
        }

        private void ResetInternal()
        {
            FileSize = -2;
            if (MemoryCache != null) { try { MemoryCache.Dispose(); } catch { } MemoryCache = null; }
            CleanupTempFiles();
            lock (LockChain) { Threads = null; }
            long prevDone = Interlocked.Exchange(ref DownloadDone, 0L);
            if (prevDone > 0) Interlocked.Add(ref DownloadEngine.GlobalDownloadDone, -prevDone);
            _speedLastDone = 0;
        }

        private void NotifyStateChanged()
        {
            var cb = OnStateChanged;
            if (cb != null) { try { cb(this); } catch { } }
        }
    }

    public sealed class DownloadTaskItem
    {
        public int Id { get; private set; }
        public DownloadOptions Options { get; private set; }
        public string Url { get { return Options.Url; } }
        public string FileName { get; private set; }
        public string FolderPath { get; private set; }
        public string LocalPath { get { return NetFile != null ? NetFile.LocalPath : Path.Combine(FolderPath, FileName); } }
        public string SourceTag { get { return Options.SourceTag ?? "手动新建"; } }
        public DateTime CreatedAt { get; private set; }
        public DateTime? CompletedAt { get; private set; }
        public long ElapsedMs { get { return _sw.ElapsedMilliseconds; } }

        public NetFile NetFile { get; private set; }
        public volatile TaskLoadState State = TaskLoadState.Waiting;
        public string ErrorMessage { get; private set; }
        public string Sha256 { get; private set; }

        private readonly Stopwatch _sw = new Stopwatch();
        private TaskCompletionSource<DownloadTaskItem> _tcs = new TaskCompletionSource<DownloadTaskItem>();
        public event Action<DownloadTaskItem> StateChanged;

        public DownloadTaskItem(DownloadOptions opts)
        {
            Id = DownloadEngine.NextTaskId();
            Options = opts;
            string dir = string.IsNullOrWhiteSpace(opts.SaveDir) ? FluxConfig.DefaultSaveDir : opts.SaveDir;
            FolderPath = dir.Replace('/', '\\').TrimEnd('\\') + "\\";
            FileName = string.IsNullOrWhiteSpace(opts.FileName)
                ? ValidatorsAndUtils.ExtractFileNameFromUrl(opts.Url)
                : ValidatorsAndUtils.SanitizeFileName(opts.FileName);
            CreatedAt = DateTime.Now;
        }

        public double Progress
        {
            get
            {
                if (State == TaskLoadState.Finished) return 1.0;
                return NetFile != null ? NetFile.Progress : 0.0;
            }
        }

        public void Start()
        {
            ErrorMessage = null;
            Sha256 = null;
            CompletedAt = null;
            _tcs = new TaskCompletionSource<DownloadTaskItem>();
            _sw.Restart();
            State = TaskLoadState.Loading;

            Options.SaveDir = FolderPath;
            Options.FileName = FileName;

            NetFile = new NetFile(Options);
            FileName = NetFile.LocalName;
            NetFile.OnFileNameUpdated = updatedName => { FileName = updatedName; };
            NetFile.OnStateChanged = OnNetFileStateChanged;
            DownloadEngine.EnqueueFile(NetFile);
            RaiseStateChanged();
        }

        public void Cancel()
        {
            if (State == TaskLoadState.Finished || State == TaskLoadState.Failed || State == TaskLoadState.Aborted)
                return;
            _sw.Stop();
            State = TaskLoadState.Aborted;
            if (NetFile != null) NetFile.Cancel();
            _tcs.TrySetResult(this);
            RaiseStateChanged();
        }

        public void Retry()
        {
            if (State == TaskLoadState.Loading) return;
            Start();
        }

        public Task<DownloadTaskItem> WaitAsync(int timeoutMs = -1)
        {
            if (timeoutMs <= 0) return _tcs.Task;
            return Task.Run(async () =>
            {
                Task completed = await Task.WhenAny(_tcs.Task, Task.Delay(timeoutMs));
                return this;
            });
        }

        public string EnsureSha256()
        {
            if (!string.IsNullOrEmpty(Sha256)) return Sha256;
            if (State == TaskLoadState.Finished && File.Exists(LocalPath))
                Sha256 = ValidatorsAndUtils.ComputeFileSha256(LocalPath);
            return Sha256;
        }

        private void OnNetFileStateChanged(NetFile file)
        {
            if (State == TaskLoadState.Aborted) return;
            if (file.State == NetState.Finish)
            {
                _sw.Stop();
                CompletedAt = DateTime.Now;
                FileName = file.LocalName;
                State = TaskLoadState.Finished;
                _tcs.TrySetResult(this);
                RaiseStateChanged();
            }
            else if (file.State == NetState.Error)
            {
                _sw.Stop();
                Exception ex = file.Errors.FirstOrDefault();
                if (ex == null && file.Sources.Count > 0) ex = file.Sources[0].Ex;
                ErrorMessage = ex != null ? FlattenError(ex) : "未知下载错误";
                State = TaskLoadState.Failed;
                _tcs.TrySetResult(this);
                RaiseStateChanged();
            }
        }

        private static string FlattenError(Exception ex)
        {
            var list = new List<string>();
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                if (!string.IsNullOrWhiteSpace(cur.Message) && !list.Contains(cur.Message.Trim()))
                    list.Add(cur.Message.Trim());
            }
            return string.Join(" -> ", list);
        }

        private void RaiseStateChanged()
        {
            var h = StateChanged;
            if (h != null) { try { h(this); } catch { } }
        }

        public Dictionary<string, object> ToApiDictionary(bool includeSha256 = false)
        {
            long totalSize = NetFile != null && NetFile.FileSize >= 0
                ? NetFile.FileSize
                : (State == TaskLoadState.Finished && File.Exists(LocalPath) ? new FileInfo(LocalPath).Length : -1L);
            long downloaded = State == TaskLoadState.Finished && totalSize >= 0
                ? totalSize
                : (NetFile != null ? Interlocked.Read(ref NetFile.DownloadDone) : 0L);

            var d = new Dictionary<string, object>
            {
                { "id", Id },
                { "url", Url },
                { "file_name", FileName },
                { "save_dir", FolderPath },
                { "local_path", LocalPath },
                { "source", SourceTag },
                { "state", State.ToString().ToLowerInvariant() },
                { "progress", Math.Round(Progress * 100.0, 2) },
                { "downloaded_bytes", downloaded },
                { "total_bytes", totalSize },
                { "speed_bps", NetFile != null ? NetFile.Speed : 0L },
                { "speed_human", ValidatorsAndUtils.FormatBytes(NetFile != null ? NetFile.Speed : 0L) + "/s" },
                { "active_threads", NetFile != null ? NetFile.ActiveThreadCount : 0 },
                { "elapsed_ms", ElapsedMs },
                { "error", ErrorMessage }
            };
            if (includeSha256 && State == TaskLoadState.Finished)
                d["sha256"] = EnsureSha256();
            else if (!string.IsNullOrEmpty(Sha256))
                d["sha256"] = Sha256;
            return d;
        }
    }

    public static class DownloadEngine
    {
        public static readonly HttpClient HttpClient;
        public static readonly string TempDownloadDir = Path.Combine(Path.GetTempPath(), "FluxDown", "Chunks");

        public static int NetTaskThreadCount;
        public static int FileRemain;
        public static long GlobalDownloadDone;
        public static long GlobalSpeed;
        public static long NetTaskSpeedLimitLeft = -1L;
        public static volatile bool IsShuttingDown;

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static int _uuidSeed = 100;
        private static int _taskIdSeed = 0;
        private static readonly Random Rng = new Random();
        private static readonly object RngLock = new object();

        private static readonly ConcurrentDictionary<int, NetFile> AllFiles = new ConcurrentDictionary<int, NetFile>();
        private static readonly List<DownloadTaskItem> TaskList = new List<DownloadTaskItem>();
        private static readonly object TaskListLock = new object();
        private static readonly List<long> SpeedSamples = new List<long>();
        private static readonly List<long> SpeedSparkline = new List<long>();
        private static readonly object SparkLock = new object();

        private static int _managerStarted;
        private static long _statLastMs;
        private static long _statLastDone;

        public static event Action<DownloadTaskItem> TaskAdded;
        public static event Action<DownloadTaskItem> AnyTaskStateChanged;

        static DownloadEngine()
        {
            ServicePointManager.Expect100Continue = false;
            ServicePointManager.DefaultConnectionLimit = 10000;
            ServicePointManager.UseNagleAlgorithm = false;
            ServicePointManager.EnableDnsRoundRobin = true;
            try
            {
                PropertyInfo p = typeof(ServicePointManager).GetProperty("ReusePort", BindingFlags.Public | BindingFlags.Static);
                if (p != null && p.CanWrite) p.SetValue(null, true, null);
            }
            catch { }
            try
            {
                ServicePointManager.SecurityProtocol =
                    SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls | (SecurityProtocolType)12288;
            }
            catch
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            }

            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 16,
                UseCookies = false
            };
            HttpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public static int ActiveThreadCount
        {
            get { return Math.Max(0, Volatile.Read(ref NetTaskThreadCount)); }
        }

        public static long GetTimeMs() { return Clock.ElapsedMilliseconds; }
        public static int NextUuid() { return Interlocked.Increment(ref _uuidSeed); }
        public static int NextTaskId() { return Interlocked.Increment(ref _taskIdSeed); }

        public static int NextRandom(int min, int max)
        {
            lock (RngLock) { return Rng.Next(min, max + 1); }
        }

        public static long[] GetSpeedSparklineSnapshot(int count = 28)
        {
            lock (SparkLock)
            {
                var arr = new long[count];
                int start = Math.Max(0, SpeedSparkline.Count - count);
                int offset = count - (SpeedSparkline.Count - start);
                for (int i = start; i < SpeedSparkline.Count; i++)
                    arr[offset + (i - start)] = SpeedSparkline[i];
                return arr;
            }
        }

        public static List<DownloadTaskItem> GetTasksSnapshot()
        {
            lock (TaskListLock) { return TaskList.ToList(); }
        }

        public static DownloadTaskItem GetTaskById(int id)
        {
            lock (TaskListLock) { return TaskList.FirstOrDefault(t => t.Id == id); }
        }

        public static DownloadTaskItem StartNewTask(DownloadOptions opts)
        {
            if (opts == null) throw new ArgumentNullException("opts");
            string urlErr = ValidatorsAndUtils.ValidateUrl(opts.Url);
            if (!string.IsNullOrEmpty(urlErr))
                throw new ArgumentException(urlErr);

            string dir = string.IsNullOrWhiteSpace(opts.SaveDir) ? FluxConfig.DefaultSaveDir : opts.SaveDir;
            dir = dir.Replace('/', '\\').TrimEnd('\\') + "\\";
            Directory.CreateDirectory(dir);
            opts.SaveDir = dir;

            if (!string.IsNullOrWhiteSpace(opts.FileName))
                opts.FileNameLocked = true;

            EnsureManagerStarted();
            var item = new DownloadTaskItem(opts);
            item.StateChanged += t =>
            {
                var ev = AnyTaskStateChanged;
                if (ev != null) { try { ev(t); } catch { } }
            };

            lock (TaskListLock)
            {
                TaskList.Insert(0, item);
            }
            item.Start();

            var added = TaskAdded;
            if (added != null) { try { added(item); } catch { } }
            return item;
        }

        public static bool RemoveTask(int id)
        {
            DownloadTaskItem item = GetTaskById(id);
            if (item == null) return false;
            if (item.State == TaskLoadState.Loading || item.State == TaskLoadState.Waiting)
                item.Cancel();
            lock (TaskListLock) { TaskList.Remove(item); }
            if (item.NetFile != null)
            {
                NetFile dummy;
                AllFiles.TryRemove(item.NetFile.Uuid, out dummy);
            }
            return true;
        }

        internal static void EnqueueFile(NetFile file)
        {
            EnsureManagerStarted();
            AllFiles[file.Uuid] = file;
            Interlocked.Increment(ref FileRemain);
        }

        public static void EnsureManagerStarted()
        {
            if (Interlocked.CompareExchange(ref _managerStarted, 1, 0) != 0)
                return;

            try { if (Directory.Exists(TempDownloadDir)) Directory.Delete(TempDownloadDir, true); } catch { }
            _statLastMs = GetTimeMs();

            new Thread(() => ThreadStarterLoop(0)) { IsBackground = true, Name = "FluxStarter0", Priority = ThreadPriority.BelowNormal }.Start();
            new Thread(() => ThreadStarterLoop(1)) { IsBackground = true, Name = "FluxStarter1", Priority = ThreadPriority.BelowNormal }.Start();
            new Thread(StatRefresherLoop) { IsBackground = true, Name = "FluxRefresher", Priority = ThreadPriority.BelowNormal }.Start();
        }

        private static void ThreadStarterLoop(int parity)
        {
            while (!IsShuttingDown)
            {
                try
                {
                    Thread.Sleep(20);
                    if (parity == 0 && Volatile.Read(ref FileRemain) <= 0)
                    {
                        foreach (var kv in AllFiles)
                        {
                            if (kv.Value.State >= NetState.Finish)
                            {
                                NetFile dummy;
                                AllFiles.TryRemove(kv.Key, out dummy);
                            }
                        }
                    }

                    var waiting = new List<NetFile>();
                    var active = new List<NetFile>();
                    foreach (NetFile f in AllFiles.Values)
                    {
                        if ((f.Uuid % 2) == parity) continue;
                        if (f.State == NetState.WaitForDownload) waiting.Add(f);
                        else if (f.State > NetState.WaitForDownload && f.State < NetState.Merge) active.Add(f);
                    }

                    foreach (NetFile f in waiting)
                    {
                        if (ActiveThreadCount >= FluxConfig.MaxThreads) break;
                        f.TryBeginThread();
                    }

                    long speedCap = FluxConfig.GetSpeedLimitBytesPerSec();
                    if (speedCap <= 0 || Interlocked.Read(ref GlobalSpeed) < speedCap)
                    {
                        foreach (NetFile f in active)
                        {
                            if (ActiveThreadCount >= FluxConfig.MaxThreads) break;
                            // Always prioritize recovering errored/watchdog-replaced chunks immediately
                            if (f.HasErroredUndoneChunk())
                            {
                                f.TryBeginThread();
                                continue;
                            }
                            int conn, dl;
                            f.GetThreadCounts(out conn, out dl);
                            if (conn <= Math.Max(2, dl))
                                f.TryBeginThread();
                        }
                    }
                }
                catch { }
            }
        }

        private static void StatRefresherLoop()
        {
            long nextTick = GetTimeMs();
            int sparkCounter = 0;
            while (!IsShuttingDown)
            {
                try
                {
                    long high = FluxConfig.GetSpeedLimitBytesPerSec();
                    if (high > 0)
                    {
                        long addQuota = (long)Math.Round(high / 10.0);
                        long cur = Interlocked.Read(ref NetTaskSpeedLimitLeft);
                        Interlocked.Exchange(ref NetTaskSpeedLimitLeft, Math.Min(high, Math.Max(0L, cur) + addQuota));
                    }
                    else
                    {
                        Interlocked.Exchange(ref NetTaskSpeedLimitLeft, -1L);
                    }

                    long now = GetTimeMs();
                    long dt = Math.Max(1L, now - _statLastMs);
                    _statLastMs = now;

                    long doneNow = Interlocked.Read(ref GlobalDownloadDone);
                    double inst = Math.Max(0.0, (doneNow - _statLastDone) / (dt / 1000.0));
                    _statLastDone = doneNow;

                    SpeedSamples.Insert(0, (long)Math.Round(inst));
                    if (SpeedSamples.Count > 25) SpeedSamples.RemoveAt(25);

                    long currentSpeed = 0;
                    if (Volatile.Read(ref FileRemain) <= 0 && ActiveThreadCount == 0)
                    {
                        SpeedSamples.Clear();
                        Interlocked.Exchange(ref GlobalSpeed, 0L);
                    }
                    else
                    {
                        long wSum = 0, wTotal = 0;
                        int w = SpeedSamples.Count;
                        for (int i = 0; i < SpeedSamples.Count; i++)
                        {
                            wSum += SpeedSamples[i] * w;
                            wTotal += w;
                            w--;
                        }
                        currentSpeed = wTotal > 0 ? (long)Math.Round(wSum / (double)wTotal) : 0L;
                        Interlocked.Exchange(ref GlobalSpeed, currentSpeed);
                    }

                    if (++sparkCounter % 3 == 0) // Every 300ms push sparkline point
                    {
                        lock (SparkLock)
                        {
                            SpeedSparkline.Add(currentSpeed);
                            if (SpeedSparkline.Count > 60) SpeedSparkline.RemoveAt(0);
                        }
                    }

                    // Every 400ms run Tail-Straggler & Dead-Socket Watchdog on active files
                    if (sparkCounter % 4 == 0)
                    {
                        foreach (NetFile f in AllFiles.Values)
                        {
                            if (f.State == NetState.Download)
                                f.RunWatchdog(now);
                        }
                    }

                    nextTick += 100;
                    long sleep = nextTick - GetTimeMs();
                    if (sleep > 0) Thread.Sleep((int)sleep);
                    else nextTick = GetTimeMs();
                }
                catch { Thread.Sleep(100); }
            }
        }

        public static void Shutdown()
        {
            IsShuttingDown = true;
            foreach (DownloadTaskItem t in GetTasksSnapshot())
            {
                if (t.State == TaskLoadState.Loading || t.State == TaskLoadState.Waiting)
                    t.Cancel();
            }
        }
    }
}
