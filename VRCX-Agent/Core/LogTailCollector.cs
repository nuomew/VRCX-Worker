using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;
using NLog;

namespace VRCX.Agent.Core;

/// <summary>
/// Incrementally tails VRChat `output_log_*.txt` using a persisted byte-offset cursor
/// and buffers unsent events in a durable local JSONL offline queue until periodic HTTP sync succeeds.
/// </summary>
public sealed class LogTailCollector
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();
    private const int MaxOfflineQueueEntries = 20000;
    private const int MaxBackfillQueueEntries = 10000;
    private const int BackfillQueueHighWatermark = 3500;
    private const int MaxHistoricalEventsPerPass = 1000;
    private const int MaxTrackedLogFiles = 500;
    private const int MaxLiveReadChunkBytes = 8 * 1024 * 1024;
    private const int MaxPeekReceipts = 32;
    private static readonly System.Text.RegularExpressions.Regex OutputLogTimestampRegex = new(
        @"^output_log_(\d{4}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2})\.txt$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private readonly struct PeekReceipt
    {
        public int LiveCount { get; init; }
        public long LiveHeadSeq { get; init; }
        public int BackfillCount { get; init; }
        public long BackfillHeadSeq { get; init; }
    }

    private readonly string _stateDir;
    private readonly string _cursorPath;
    private readonly string _queuePath;
    private readonly string _backfillQueuePath;
    private readonly string _retryPath;
    internal sealed record FailedUpload(string Destination, GameLogEventItem Event, int Attempts, bool Oversized = false);
    private readonly List<FailedUpload> _retries = new();
    private readonly VrcLogParser _parser;
    private readonly object _pollLock = new();

    private LogCursorState _cursor = new();
    private readonly List<GameLogEventItem> _queue = new();
    private readonly List<GameLogEventItem> _backfillQueue = new();
    private long _queueHeadSeq;
    private long _backfillHeadSeq;
    private long _nextPeekToken;
    private readonly Dictionary<long, PeekReceipt> _peekReceipts = new();
    private readonly Queue<long> _peekReceiptOrder = new();
    private bool _cursorExistedOnLoad;
    private string _pendingLocationFileName = string.Empty;
    private long _pendingLocationDiskOffset = -1;
    private long _liveReadMemoryOffset = -1;
    private long _pendingLocationDetectedAtMonoMs;

    internal TimeSpan PendingLocationFlushDelay { get; set; } = TimeSpan.FromSeconds(10);

    public sealed record LiveRoomSnapshot(
        string CurrentLocation,
        string CurrentWorldId,
        string CurrentWorldName,
        int CurrentPlayerCount,
        List<AgentPlayerSnapshot> PlayerDetails,
        List<Dictionary<string, string>> PlayersForMetadata);

    public event Action<GameLogEventItem>? ScreenshotCaptured;
    public event Action? WorldStateChanged;

    public VrcLogParser Parser => _parser;

    private LiveRoomSnapshot CaptureLiveRoomSnapshotLocked()
    {
        return new LiveRoomSnapshot(
            _parser.CurrentLocation,
            _parser.CurrentWorldId,
            _parser.CurrentWorldName,
            _parser.CurrentPlayerCount,
            _parser.SnapshotCurrentPlayerDetails(),
            new List<Dictionary<string, string>>(_parser.SnapshotCurrentPlayers()));
    }

    public LiveRoomSnapshot SnapshotLiveRoomState()
    {
        lock (_pollLock)
        {
            return CaptureLiveRoomSnapshotLocked();
        }
    }

    internal static string? TryExtractLogFilenameTimestamp(string filePath)
    {
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName)) return null;
        var m = OutputLogTimestampRegex.Match(fileName);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static (bool HasTimestamp, string TimestampKey, long WriteTicksUtc, string FileName) BuildChronologicalSortKey(string filePath)
    {
        string fileName = Path.GetFileName(filePath) ?? string.Empty;
        string? ts = TryExtractLogFilenameTimestamp(filePath);
        if (ts != null)
        {
            return (true, ts, 0L, fileName);
        }
        long ticks = 0L;
        try { ticks = File.GetLastWriteTimeUtc(filePath).Ticks; } catch { /* ignore */ }
        return (false, string.Empty, ticks, fileName);
    }

    private static (bool HasTimestamp, string TimestampKey, long WriteTicksUtc, string FileName) BuildChronologicalSortKey(FileInfo fi)
    {
        string fileName = fi.Name ?? string.Empty;
        string? ts = TryExtractLogFilenameTimestamp(fileName);
        if (ts != null)
        {
            return (true, ts, 0L, fileName);
        }
        long ticks = 0L;
        try { ticks = fi.LastWriteTimeUtc.Ticks; } catch { /* ignore */ }
        return (false, string.Empty, ticks, fileName);
    }

    private static int CompareLogFileInfosChronologically(FileInfo leftInfo, FileInfo rightInfo)
    {
        var left = BuildChronologicalSortKey(leftInfo);
        var right = BuildChronologicalSortKey(rightInfo);

        int hasTsCmp = left.HasTimestamp.CompareTo(right.HasTimestamp);
        if (hasTsCmp != 0) return hasTsCmp;

        if (left.HasTimestamp)
        {
            int tsCmp = StringComparer.Ordinal.Compare(left.TimestampKey, right.TimestampKey);
            if (tsCmp != 0) return tsCmp;
        }
        else
        {
            int timeCmp = left.WriteTicksUtc.CompareTo(right.WriteTicksUtc);
            if (timeCmp != 0) return timeCmp;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(left.FileName, right.FileName);
    }

    internal static int CompareLogFilesChronologically(string leftPath, string rightPath)
    {
        // Strict total-order key: non-timestamped fallback files sort before standard VRChat
        // `output_log_YYYY-MM-DD_HH-mm-ss.txt` files, guaranteeing transitivity for List.Sort.
        var left = BuildChronologicalSortKey(leftPath);
        var right = BuildChronologicalSortKey(rightPath);

        int hasTsCmp = left.HasTimestamp.CompareTo(right.HasTimestamp);
        if (hasTsCmp != 0) return hasTsCmp;

        if (left.HasTimestamp)
        {
            int tsCmp = StringComparer.Ordinal.Compare(left.TimestampKey, right.TimestampKey);
            if (tsCmp != 0) return tsCmp;
        }
        else
        {
            int timeCmp = left.WriteTicksUtc.CompareTo(right.WriteTicksUtc);
            if (timeCmp != 0) return timeCmp;
        }

        return StringComparer.OrdinalIgnoreCase.Compare(left.FileName, right.FileName);
    }

    public int LiveQueueCount
    {
        get
        {
            lock (_queue)
            {
                return _queue.Count;
            }
        }
    }

    public int BackfillQueueCount
    {
        get
        {
            lock (_queue)
            {
                return _backfillQueue.Count;
            }
        }
    }

    public int OfflineQueueCount
    {
        get
        {
            lock (_queue)
            {
                return _queue.Count + _backfillQueue.Count + _retries.Count;
            }
        }
    }

    public LogTailCollector(string stateDir, VrcLogParser? parser = null)
    {
        _stateDir = stateDir;
        Directory.CreateDirectory(_stateDir);
        _cursorPath = Path.Combine(_stateDir, "cursor.json");
        _queuePath = Path.Combine(_stateDir, "offline-queue.jsonl");
        _backfillQueuePath = Path.Combine(_stateDir, "backfill-queue.jsonl");
        _retryPath = Path.Combine(_stateDir, "failed-uploads.jsonl");
        _parser = parser ?? new VrcLogParser();

        LoadPersistedState();
    }

    /// <summary>
    /// Seeds completed historical file offsets once on first initialization from another same-origin
    /// companion cursor (read-only), skipping the source's latest active file so trailing un-uploaded
    /// events are still captured and deduplicated cleanly on the cloud without re-backfilling old logs.
    /// Refuses to seed if the source companion still has pending unsent queue files or lacks an active FileName.
    /// </summary>
    public int TrySeedHistoricalOffsetsFromCursorFile(string sourceCursorPath)
    {
        if (string.IsNullOrWhiteSpace(sourceCursorPath) || !File.Exists(sourceCursorPath))
        {
            return 0;
        }

        lock (_pollLock)
        {
            if (_cursorExistedOnLoad || _cursor.FileOffsets.Count > 0 || !string.IsNullOrWhiteSpace(_cursor.FileName))
            {
                return 0;
            }
            lock (_queue)
            {
                if (_queue.Count > 0 || _backfillQueue.Count > 0)
                {
                    return 0;
                }
            }

            try
            {
                // If the source companion still has unsent events sitting in its local queues, do not skip
                // historical files — otherwise events stranded in the old companion's queue could be lost.
                // Resolve full path first so relative filenames (e.g. "cursor.json") still inspect their directory.
                string fullSourcePath = Path.GetFullPath(sourceCursorPath);
                string? sourceDir = Path.GetDirectoryName(fullSourcePath);
                if (!string.IsNullOrEmpty(sourceDir))
                {
                    if (HasPendingQueueEntries(Path.Combine(sourceDir, "offline-queue.jsonl")) ||
                        HasPendingQueueEntries(Path.Combine(sourceDir, "backfill-queue.jsonl")))
                    {
                        Log.Info("Skipped seeding historical offsets from {Path}: source companion still has unsent queued events.", fullSourcePath);
                        return 0;
                    }
                }

                string raw = File.ReadAllText(fullSourcePath, Encoding.UTF8);
                var parsed = JsonConvert.DeserializeObject<LogCursorState>(raw);
                if (parsed?.FileOffsets == null || parsed.FileOffsets.Count == 0)
                {
                    return 0;
                }

                string skipActiveFile = (parsed.FileName ?? string.Empty).Trim();
                if (!IsValidTrackedOutputLogFileName(skipActiveFile))
                {
                    // Without a valid active output_log_*.txt FileName we cannot safely distinguish the active file from completed ones.
                    return 0;
                }

                var candidates = new List<(string FileName, long Offset)>();
                foreach (var kvp in parsed.FileOffsets)
                {
                    string fileName = (kvp.Key ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(fileName) || kvp.Value <= 0)
                    {
                        continue;
                    }
                    if (!IsValidTrackedOutputLogFileName(fileName))
                    {
                        continue;
                    }
                    if (string.Equals(fileName, skipActiveFile, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    candidates.Add((fileName, kvp.Value));
                }

                if (candidates.Count > MaxTrackedLogFiles)
                {
                    candidates.Sort((a, b) => CompareLogFilesChronologically(a.FileName, b.FileName));
                    candidates.RemoveRange(0, candidates.Count - MaxTrackedLogFiles);
                }

                int imported = 0;
                foreach ((string fileName, long offset) in candidates)
                {
                    _cursor.FileOffsets[fileName] = offset;
                    imported++;
                }

                if (imported > 0)
                {
                    _cursorExistedOnLoad = true;
                    SaveCursor();
                    Log.Info("Seeded {Count} completed historical log offset(s) from existing companion cursor.", imported);
                }
                return imported;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Skipped seeding historical offsets from {Path}", sourceCursorPath);
                return 0;
            }
        }
    }

    private static bool IsValidTrackedOutputLogFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        if (fileName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return false;
        if (!string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal)) return false;
        return fileName.StartsWith("output_log_", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasPendingQueueEntries(string queueFilePath)
    {
        try
        {
            var fi = new FileInfo(queueFilePath);
            if (!fi.Exists || fi.Length == 0)
            {
                return false;
            }
            foreach (string line in File.ReadLines(queueFilePath, Encoding.UTF8))
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            // Conservative fallback: if the source queue file exists but cannot be inspected, refuse to skip history.
            return File.Exists(queueFilePath);
        }
    }

    public static string ResolveDefaultVrChatLogDirectory()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            return string.Empty;
        }
        // Standard Windows path: %USERPROFILE%\AppData\LocalLow\VRChat\VRChat
        string? appDataRoot = Directory.GetParent(localAppData)?.FullName;
        if (!string.IsNullOrEmpty(appDataRoot))
        {
            string localLow = Path.Combine(appDataRoot, "LocalLow", "VRChat", "VRChat");
            if (Directory.Exists(localLow))
            {
                return localLow;
            }
        }
        return Path.Combine(localAppData, "VRChat", "VRChat");
    }

    public LogCursorState SnapshotCursor()
    {
        lock (_pollLock)
        {
            return _cursor.Clone();
        }
    }

    /// <summary>
    /// Reads up to `maxCount` queued events without removing them or mutating receipt tracking,
    /// so read-only callers never evict in-flight PeekBatchWithSeq receipts.
    /// </summary>
    public List<GameLogEventItem> PeekBatch(int maxCount = 50)
    {
        lock (_queue)
        {
            return ReadBatchSliceLocked(maxCount, out _, out _);
        }
    }

    /// <summary>
    /// Reads up to `maxCount` queued events prioritizing live active-log events ahead of historical backfill,
    /// along with a bounded receipt token so concurrent live arrivals or queue evictions never cause
    /// AcknowledgeBatch to drop un-uploaded events.
    /// </summary>
    public (List<GameLogEventItem> Items, long HeadSeq) PeekBatchWithSeq(int maxCount = 50)
    {
        lock (_queue)
        {
            List<GameLogEventItem> items = ReadBatchSliceLocked(maxCount, out int liveTaken, out int backfillTaken);
            if (liveTaken == 0 && backfillTaken == 0)
            {
                return (items, 0L);
            }

            long token = ++_nextPeekToken;
            _peekReceipts[token] = new PeekReceipt
            {
                LiveCount = liveTaken,
                LiveHeadSeq = _queueHeadSeq,
                BackfillCount = backfillTaken,
                BackfillHeadSeq = _backfillHeadSeq
            };
            _peekReceiptOrder.Enqueue(token);
            while (_peekReceiptOrder.Count > MaxPeekReceipts)
            {
                long staleToken = _peekReceiptOrder.Dequeue();
                _peekReceipts.Remove(staleToken);
            }
            return (items, token);
        }
    }

    private List<GameLogEventItem> ReadBatchSliceLocked(int maxCount, out int liveTaken, out int backfillTaken)
    {
        int cap = Math.Max(maxCount, 1);
        liveTaken = Math.Min(cap, _queue.Count);
        int remaining = cap - liveTaken;
        backfillTaken = remaining > 0 ? Math.Min(remaining, _backfillQueue.Count) : 0;

        var items = new List<GameLogEventItem>(liveTaken + backfillTaken);
        if (liveTaken > 0)
        {
            items.AddRange(_queue.GetRange(0, liveTaken));
        }
        if (backfillTaken > 0)
        {
            items.AddRange(_backfillQueue.GetRange(0, backfillTaken));
        }
        return items;
    }

    /// <summary>
    /// Removes up to `count` oldest events (live first, then backfill) after HTTP 200 ingest confirmation.
    /// </summary>
    public void AcknowledgeBatch(int count)
    {
        if (count <= 0) return;
        lock (_queue)
        {
            int remaining = count;
            bool liveChanged = false;
            bool backfillChanged = false;

            int liveRemove = Math.Min(remaining, _queue.Count);
            if (liveRemove > 0)
            {
                _queue.RemoveRange(0, liveRemove);
                _queueHeadSeq += liveRemove;
                remaining -= liveRemove;
                liveChanged = true;
            }
            if (remaining > 0 && _backfillQueue.Count > 0)
            {
                int bfRemove = Math.Min(remaining, _backfillQueue.Count);
                _backfillQueue.RemoveRange(0, bfRemove);
                _backfillHeadSeq += bfRemove;
                backfillChanged = true;
            }

            if (liveChanged) PersistQueueLocked();
            if (backfillChanged) PersistBackfillQueueLocked();
        }
    }

    /// <summary>
    /// Receipt-guarded acknowledgment: removes only the exact live/backfill slices observed when
    /// `PeekBatchWithSeq` issued `expectedHeadSeq`, adjusted for any head evictions while the HTTP
    /// request was in flight, so newly arriving live events are never accidentally dropped.
    /// </summary>
    public void AcknowledgeBatch(int count, long expectedHeadSeq)
    {
        if (count <= 0) return;
        lock (_queue)
        {
            if (!_peekReceipts.Remove(expectedHeadSeq, out PeekReceipt receipt))
            {
                return;
            }

            int liveTarget = Math.Min(count, receipt.LiveCount);
            int backfillTarget = Math.Min(Math.Max(0, count - liveTarget), receipt.BackfillCount);
            bool liveChanged = false;
            bool backfillChanged = false;

            if (liveTarget > 0)
            {
                long liveEvicted = Math.Max(0L, _queueHeadSeq - receipt.LiveHeadSeq);
                long liveRemaining = liveTarget - liveEvicted;
                if (liveRemaining > 0 && _queue.Count > 0)
                {
                    int removeLive = (int)Math.Min(liveRemaining, _queue.Count);
                    _queue.RemoveRange(0, removeLive);
                    _queueHeadSeq += removeLive;
                    liveChanged = true;
                }
            }

            if (backfillTarget > 0)
            {
                long bfEvicted = Math.Max(0L, _backfillHeadSeq - receipt.BackfillHeadSeq);
                long bfRemaining = backfillTarget - bfEvicted;
                if (bfRemaining > 0 && _backfillQueue.Count > 0)
                {
                    int removeBf = (int)Math.Min(bfRemaining, _backfillQueue.Count);
                    _backfillQueue.RemoveRange(0, removeBf);
                    _backfillHeadSeq += removeBf;
                    backfillChanged = true;
                }
            }

            if (liveChanged) PersistQueueLocked();
            if (backfillChanged) PersistBackfillQueueLocked();
        }
    }

    /// <summary>
    /// Scans all `output_log_*.txt` files in chronological order:
    /// - Historical log files (older than the latest file) are backfilled once each using an isolated parser
    ///   so they never overwrite live room/player state or trigger duplicate screenshot re-embedding.
    /// - The latest log file is incrementally tailed using the live `_parser` with persisted byte offsets.
    /// Returns the total number of newly parsed GameLog events.
    /// </summary>
    public int PollLogDirectory(string logDirectory)
    {
        if (string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
        {
            return 0;
        }

        var capturedScreenshots = new List<GameLogEventItem>();
        bool worldStateMutated = false;
        int totalParsed = 0;

        lock (_pollLock)
        {
            List<FileInfo> orderedInfos = new DirectoryInfo(logDirectory)
                .EnumerateFiles("output_log_*.txt", SearchOption.TopDirectoryOnly)
                .ToList();
            orderedInfos.Sort(CompareLogFileInfosChronologically);

            if (orderedInfos.Count == 0)
            {
                return 0;
            }

            FileInfo latestInfo = orderedInfos[orderedInfos.Count - 1];
            string latestFile = latestInfo.FullName;
            string latestName = latestInfo.Name;
            bool cursorDirty = false;

            // Never regress backwards to an older timestamped log file if an older VRChat process flushed late.
            if (!string.IsNullOrWhiteSpace(_cursor.FileName) &&
                !string.Equals(_cursor.FileName, latestName, StringComparison.OrdinalIgnoreCase))
            {
                string? curTs = TryExtractLogFilenameTimestamp(_cursor.FileName);
                string? latestTs = TryExtractLogFilenameTimestamp(latestName);
                if (curTs != null && latestTs != null && StringComparer.Ordinal.Compare(latestTs, curTs) < 0)
                {
                    FileInfo? activeInfo = orderedInfos.FirstOrDefault(
                        f => string.Equals(f.Name, _cursor.FileName, StringComparison.OrdinalIgnoreCase));
                    if (activeInfo != null)
                    {
                        latestInfo = activeInfo;
                        latestFile = activeInfo.FullName;
                        latestName = _cursor.FileName;
                    }
                }
            }

            // 0. If VRChat rotated to a new output_log_*.txt, drain any remaining tail of the previous active file
            //    through the live parser before resetting transient room/player state for the new session.
            if (!string.IsNullOrWhiteSpace(_cursor.FileName) &&
                !string.Equals(_cursor.FileName, latestName, StringComparison.OrdinalIgnoreCase))
            {
                FileInfo? prevInfo = orderedInfos.FirstOrDefault(
                    f => string.Equals(f.Name, _cursor.FileName, StringComparison.OrdinalIgnoreCase));
                if (prevInfo != null)
                {
                    totalParsed += DrainRotatedActiveFileLocked(prevInfo.FullName, capturedScreenshots, out bool prevUpdated, out bool prevMutated);
                    cursorDirty |= prevUpdated;
                    worldStateMutated |= prevMutated;
                }
                _parser.ResetSessionState();
                ClearPendingLocationTracking();
                _liveParserWarmupDone = true;
            }

            // 1. Tail the active/latest output_log_*.txt FIRST so real-time room joins and player joins/leaves
            //    enter the high-priority live queue immediately without ever waiting behind historical backfill.
            totalParsed += ReadLatestLogFile(latestFile, capturedScreenshots, out bool latestCursorUpdated, out bool latestMutated);
            cursorDirty |= latestCursorUpdated;
            worldStateMutated |= latestMutated;

            // 2. Backfill any unread historical output_log_*.txt files oldest-first into the lower-priority
            //    backfill queue (chunked & paused once BackfillQueueCount reaches BackfillQueueHighWatermark).
            foreach (FileInfo histInfo in orderedInfos)
            {
                if (string.Equals(histInfo.Name, latestName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                if (BackfillQueueCount >= BackfillQueueHighWatermark)
                {
                    break;
                }
                // Fast zero-IO skip: historical file already fully read based on cached directory enumeration length.
                if (_cursor.FileOffsets.TryGetValue(histInfo.Name, out long recordedHistOffset) && histInfo.Length <= recordedHistOffset)
                {
                    continue;
                }
                int added = ReadHistoricalLogFile(histInfo.FullName, histInfo.Length, out bool fileCursorUpdated);
                totalParsed += added;
                cursorDirty |= fileCursorUpdated;
            }

            if (cursorDirty)
            {
                PruneTrackedOffsets(orderedInfos);
                SaveCursor();
            }
        }

        // Fire events outside _pollLock to avoid re-entrancy deadlocks.
        foreach (GameLogEventItem shot in capturedScreenshots)
        {
            ScreenshotCaptured?.Invoke(shot);
        }

        if (worldStateMutated)
        {
            WorldStateChanged?.Invoke();
        }

        return totalParsed;
    }

    private int ReadHistoricalLogFile(string filePath, long knownFileLen, out bool cursorUpdated)
    {
        cursorUpdated = false;
        string fileName = Path.GetFileName(filePath);
        long fileLen = knownFileLen;
        if (fileLen < 0)
        {
            try { fileLen = new FileInfo(filePath).Length; }
            catch { return 0; }
        }

        long startOffset = 0;
        if (_cursor.FileOffsets.TryGetValue(fileName, out long recordedOffset))
        {
            if (fileLen <= recordedOffset)
            {
                return 0;
            }
            startOffset = recordedOffset;
        }

        var isolatedParser = new VrcLogParser();
        var batch = new List<GameLogEventItem>();
        long endPosition = startOffset;

        try
        {
            if (startOffset > 0)
            {
                WarmUpIsolatedParserFromPrefix(isolatedParser, filePath, startOffset);
            }

            // Chunk historical backfill into bounded passes (<= MaxHistoricalEventsPerPass events)
            // with exact byte-offset checkpoints so huge legacy log files never overflow MaxOfflineQueueEntries.
            long scanOffset = startOffset;
            bool hitEventCap = false;
            while (scanOffset < fileLen && !hitEventCap)
            {
                List<(string Line, long LineStartOffset, long LineEndOffset)> lines = ReadCompleteLinesWithOffsets(
                    filePath,
                    scanOffset,
                    out long chunkEndOffset);

                if (lines.Count == 0 && chunkEndOffset > scanOffset)
                {
                    // Oversized single line (> MaxLiveReadChunkBytes) was safely skipped to its trailing '\n'.
                    scanOffset = chunkEndOffset;
                    endPosition = chunkEndOffset;
                    continue;
                }

                if (lines.Count == 0 || chunkEndOffset <= scanOffset)
                {
                    // Trailing final line without a newline at EOF: read remaining bytes directly without StreamReader over-buffering.
                    long tailBytesLen = fileLen - scanOffset;
                    if (tailBytesLen > 0 && tailBytesLen <= MaxLiveReadChunkBytes)
                    {
                        using var fsTail = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        fsTail.Seek(scanOffset, SeekOrigin.Begin);
                        int wantedLen = (int)tailBytesLen;
                        byte[] tailBuf = ArrayPool<byte>.Shared.Rent(wantedLen);
                        try
                        {
                            int tailRead = 0;
                            while (tailRead < wantedLen)
                            {
                                int n = fsTail.Read(tailBuf, tailRead, wantedLen - tailRead);
                                if (n == 0) break;
                                tailRead += n;
                            }
                            if (tailRead > 0)
                            {
                                int startIdx = (scanOffset == 0 && tailRead >= 3 && tailBuf[0] == 0xEF && tailBuf[1] == 0xBB && tailBuf[2] == 0xBF) ? 3 : 0;
                                int len = tailRead - startIdx;
                                if (len > 0 && tailBuf[startIdx + len - 1] == (byte)'\r') len--;
                                string tailLine = Encoding.UTF8.GetString(tailBuf, startIdx, len);
                                GameLogEventItem? ev = isolatedParser.ParseLine(tailLine);
                                if (ev != null)
                                {
                                    if (ev.Type != "Location")
                                    {
                                        GameLogEventItem? pendingLoc = isolatedParser.FlushPendingLocation();
                                        if (pendingLoc != null) batch.Add(pendingLoc);
                                    }
                                    batch.Add(ev);
                                }
                            }
                            endPosition = scanOffset + tailRead;
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(tailBuf);
                        }
                    }
                    else
                    {
                        endPosition = fileLen;
                    }
                    break;
                }

                long safeChunkOffset = scanOffset;
                foreach ((string line, long lineStart, long lineEnd) in lines)
                {
                    bool hadPendingBefore = isolatedParser.HasPendingLocation;
                    GameLogEventItem? ev = isolatedParser.ParseLine(line);
                    if (ev != null)
                    {
                        if (ev.Type != "Location")
                        {
                            GameLogEventItem? pendingLoc = isolatedParser.FlushPendingLocation();
                            if (pendingLoc != null)
                            {
                                batch.Add(pendingLoc);
                            }
                        }
                        batch.Add(ev);
                    }

                    if (!isolatedParser.HasPendingLocation)
                    {
                        safeChunkOffset = lineEnd;
                    }
                    else if (!hadPendingBefore)
                    {
                        safeChunkOffset = lineStart;
                    }

                    if (batch.Count >= MaxHistoricalEventsPerPass && !isolatedParser.HasPendingLocation)
                    {
                        endPosition = lineEnd;
                        hitEventCap = true;
                        break;
                    }
                }

                if (!hitEventCap)
                {
                    scanOffset = chunkEndOffset;
                    endPosition = isolatedParser.HasPendingLocation ? safeChunkOffset : chunkEndOffset;
                }
            }

            if (!hitEventCap && endPosition >= fileLen)
            {
                GameLogEventItem? trailingLoc = isolatedParser.FlushPendingLocation();
                if (trailingLoc != null)
                {
                    batch.Add(trailingLoc);
                }
                endPosition = Math.Max(endPosition, fileLen);
            }
            else if (!hitEventCap && isolatedParser.HasPendingLocation && endPosition < fileLen)
            {
                // Flush trailing Joining without Entering Room at EOF of historical file.
                GameLogEventItem? trailingLoc = isolatedParser.FlushPendingLocation();
                if (trailingLoc != null)
                {
                    batch.Add(trailingLoc);
                }
                endPosition = Math.Max(endPosition, fileLen);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to read historical VRChat log {File}", fileName);
            return 0;
        }

        if (batch.Count > 0)
        {
            EnqueueBackfillEventsBatch(batch);
            Log.Info("Backfilled {Count} historical GameLog event(s) from {File}.", batch.Count, fileName);
        }

        if (endPosition > startOffset || !_cursor.FileOffsets.ContainsKey(fileName))
        {
            _cursor.FileOffsets[fileName] = endPosition;
            cursorUpdated = true;
        }
        return batch.Count;
    }

    private static void WarmUpIsolatedParserFromPrefix(VrcLogParser parser, string filePath, long upToOffset)
    {
        if (upToOffset <= 0) return;
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long limit = Math.Min(upToOffset, fs.Length);
            using var bounded = new BoundedReadStream(fs, limit);
            using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                parser.ParseLine(line);
            }
            parser.FlushPendingLocation();
        }
        catch
        {
            // Non-fatal context warmup
        }
    }

    private bool _liveParserWarmupDone;

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _remaining = Math.Max(0, maxBytes);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            int toRead = (int)Math.Min(count, _remaining);
            int read = _inner.Read(buffer, offset, toRead);
            _remaining -= read;
            return read;
        }
    }

    private void WarmUpLiveParserFromPrefix(string latestFile, long upToOffset)
    {
        if (_liveParserWarmupDone || upToOffset <= 0)
        {
            _liveParserWarmupDone = true;
            return;
        }
        _liveParserWarmupDone = true;

        try
        {
            using var fs = new FileStream(latestFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long limit = Math.Min(upToOffset, fs.Length);
            using var bounded = new BoundedReadStream(fs, limit);
            using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);

            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                _parser.ParseLine(line);
            }
            _parser.FlushPendingLocation();
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to warm up live parser room state from {File}", Path.GetFileName(latestFile));
        }
    }

    private static long GetLiveLogLength(string path)
    {
        // Windows directory listings can report zero until the writer closes. Never use
        // that cached length for EOF or truncation decisions on a still-open session.
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(ex, "Cannot inspect active VRChat log {File}; preserving cursor", Path.GetFileName(path));
            return -1;
        }
    }

    private int DrainRotatedActiveFileLocked(
        string prevFile,
        List<GameLogEventItem> screenshots,
        out bool cursorUpdated,
        out bool stateMutated)
    {
        cursorUpdated = false;
        stateMutated = false;
        string fileName = Path.GetFileName(prevFile);
        long fileLen = GetLiveLogLength(prevFile);
        if (fileLen < 0) return 0;

        long persistedOffset = _cursor.FileOffsets.TryGetValue(fileName, out long mapped)
            ? (fileLen < mapped ? 0 : mapped)
            : (fileLen < _cursor.ByteOffset ? 0 : _cursor.ByteOffset);

        // If _parser already buffered a pending Joining line from this rotated file, resume draining from
        // _liveReadMemoryOffset (after that Joining line) instead of re-reading from the rolled-back disk cursor.
        bool resumeAfterPending =
            _parser.HasPendingLocation &&
            _pendingLocationDiskOffset >= 0 &&
            _liveReadMemoryOffset >= _pendingLocationDiskOffset &&
            fileLen >= _liveReadMemoryOffset &&
            string.Equals(_pendingLocationFileName, fileName, StringComparison.OrdinalIgnoreCase);

        long offset = resumeAfterPending ? _liveReadMemoryOffset : persistedOffset;

        if (!resumeAfterPending && offset > 0 && !_liveParserWarmupDone)
        {
            WarmUpLiveParserFromPrefix(prevFile, offset);
        }

        var batch = new List<GameLogEventItem>();
        long endPosition = offset;

        if (fileLen > offset)
        {
            try
            {
                using var fs = new FileStream(prevFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                fs.Seek(offset, SeekOrigin.Begin);
                using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: offset == 0, bufferSize: 8192, leaveOpen: true);
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    ProcessLiveLine(line, batch, screenshots, ref stateMutated);
                }
                endPosition = fs.Position;
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "Failed to drain rotated active log {File}", fileName);
                return 0;
            }
        }

        GameLogEventItem? trailingLoc = _parser.FlushPendingLocation();
        if (trailingLoc != null)
        {
            batch.Add(trailingLoc);
            _cursor.LastEventDt = trailingLoc.CreatedAt;
            stateMutated = true;
        }
        ClearPendingLocationTracking();

        if (batch.Count > 0)
        {
            EnqueueEventsBatch(batch);
        }

        _cursor.FileOffsets[fileName] = endPosition;
        cursorUpdated = true;
        return batch.Count;
    }

    private static List<(string Line, long LineStartOffset, long LineEndOffset)> ReadCompleteLinesWithOffsets(
        string filePath,
        long startOffset,
        out long nextOffset)
    {
        var lines = new List<(string Line, long LineStartOffset, long LineEndOffset)>();
        nextOffset = startOffset;

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long remaining = fs.Length - startOffset;
        if (remaining <= 0)
        {
            return lines;
        }

        int toRead = (int)Math.Min(remaining, MaxLiveReadChunkBytes);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(toRead);
        try
        {
            fs.Seek(startOffset, SeekOrigin.Begin);
            int readTotal = 0;
            while (readTotal < toRead)
            {
                int n = fs.Read(buffer, readTotal, toRead - readTotal);
                if (n == 0) break;
                readTotal += n;
            }
            if (readTotal <= 0)
            {
                return lines;
            }

            // Only advance through the last newline byte so half-written lines are deferred until complete.
            int lastNewline = Array.LastIndexOf(buffer, (byte)'\n', readTotal - 1);
            if (lastNewline < 0)
            {
                // Guard against livelock when a single log line exceeds MaxLiveReadChunkBytes (8 MiB):
                // scan forward in pooled 64 KiB chunks until the terminating '\n' and skip past the oversized noise line.
                if (readTotal >= MaxLiveReadChunkBytes && remaining > MaxLiveReadChunkBytes)
                {
                    byte[] scanBuf = ArrayPool<byte>.Shared.Rent(64 * 1024);
                    try
                    {
                        long pos = startOffset + readTotal;
                        while (true)
                        {
                            int n = fs.Read(scanBuf, 0, 64 * 1024);
                            if (n <= 0)
                            {
                                // Still actively being written without '\n' yet: wait without advancing past incomplete line.
                                return lines;
                            }
                            int nlIdx = Array.IndexOf(scanBuf, (byte)'\n', 0, n);
                            if (nlIdx >= 0)
                            {
                                nextOffset = pos + nlIdx + 1;
                                Log.Warn("Skipped oversized single VRChat log line ({Bytes} bytes) to prevent tail livelock.", nextOffset - startOffset);
                                return lines;
                            }
                            pos += n;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(scanBuf);
                    }
                }
                return lines;
            }

            int consumeLen = lastNewline + 1;
            int bytePos = 0;
            if (startOffset == 0 && consumeLen >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
            {
                bytePos = 3;
            }

            while (bytePos < consumeLen)
            {
                int nl = Array.IndexOf(buffer, (byte)'\n', bytePos, consumeLen - bytePos);
                if (nl < 0) break;
                int contentLen = nl - bytePos;
                if (contentLen > 0 && buffer[nl - 1] == (byte)'\r')
                {
                    contentLen--;
                }
                string lineText = Encoding.UTF8.GetString(buffer, bytePos, contentLen);
                long lineStartOffset = startOffset + bytePos;
                long lineEndOffset = startOffset + nl + 1;
                lines.Add((lineText, lineStartOffset, lineEndOffset));
                bytePos = nl + 1;
            }

            nextOffset = startOffset + consumeLen;
            return lines;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private void ClearPendingLocationTracking()
    {
        _pendingLocationFileName = string.Empty;
        _pendingLocationDiskOffset = -1;
        _liveReadMemoryOffset = -1;
        _pendingLocationDetectedAtMonoMs = 0;
    }

    /// <summary>
    /// Flushes any trailing buffered Joining event (for example on graceful shutdown)
    /// and persists the advanced cursor so no location event is lost across restarts.
    /// </summary>
    public int FlushPendingLocationNow()
    {
        lock (_pollLock)
        {
            GameLogEventItem? flushed = _parser.FlushPendingLocation();
            if (flushed == null)
            {
                ClearPendingLocationTracking();
                return 0;
            }
            EnqueueEventsBatch(new List<GameLogEventItem> { flushed });
            _cursor.LastEventDt = flushed.CreatedAt;
            if (!string.IsNullOrEmpty(_pendingLocationFileName) && _liveReadMemoryOffset >= 0)
            {
                _cursor.FileName = _pendingLocationFileName;
                _cursor.ByteOffset = _liveReadMemoryOffset;
                _cursor.FileOffsets[_pendingLocationFileName] = _liveReadMemoryOffset;
            }
            ClearPendingLocationTracking();
            SaveCursor();
            return 1;
        }
    }

    private void ProcessLiveLine(
        string line,
        List<GameLogEventItem> batch,
        List<GameLogEventItem> screenshots,
        ref bool stateMutated)
    {
        string prevLoc = _parser.CurrentLocation;
        string prevWorld = _parser.CurrentWorldName;
        int prevPlayers = _parser.CurrentPlayerCount;

        GameLogEventItem? ev = _parser.ParseLine(line);
        if (ev != null)
        {
            if (ev.Type != "Location")
            {
                GameLogEventItem? pendingLoc = _parser.FlushPendingLocation();
                if (pendingLoc != null)
                {
                    batch.Add(pendingLoc);
                }
            }
            batch.Add(ev);
            _cursor.LastEventDt = ev.CreatedAt;

            if (!string.IsNullOrEmpty(ev.LocalScreenshotPath))
            {
                // Capture the exact room/player state at the moment of the screenshot line before subsequent
                // OnLeftRoom / Joining / log rotation events mutate _parser.
                ev.CapturedRoomSnapshot = CaptureLiveRoomSnapshotLocked();
                screenshots.Add(ev);
            }
        }

        if (prevLoc != _parser.CurrentLocation ||
            prevWorld != _parser.CurrentWorldName ||
            prevPlayers != _parser.CurrentPlayerCount ||
            (ev != null && ev.Type is "Location" or "OnPlayerJoined" or "OnPlayerLeft" or "PortalSpawn" or "Event"))
        {
            stateMutated = true;
        }
    }

    private int ReadLatestLogFile(
        string latestFile,
        List<GameLogEventItem> screenshots,
        out bool cursorUpdated,
        out bool stateMutated)
    {
        cursorUpdated = false;
        stateMutated = false;
        string fileName = Path.GetFileName(latestFile);
        long fileLen = GetLiveLogLength(latestFile);
        if (fileLen < 0) return 0;

        long persistedOffset;
        bool fileTruncated = false;
        if (_cursor.FileOffsets.TryGetValue(fileName, out long mappedOffset))
        {
            if (fileLen < mappedOffset)
            {
                persistedOffset = 0;
                fileTruncated = true;
            }
            else
            {
                persistedOffset = mappedOffset;
            }
        }
        else if (string.Equals(_cursor.FileName, fileName, StringComparison.OrdinalIgnoreCase))
        {
            if (fileLen < _cursor.ByteOffset)
            {
                persistedOffset = 0;
                fileTruncated = true;
            }
            else
            {
                persistedOffset = _cursor.ByteOffset;
            }
        }
        else
        {
            persistedOffset = 0;
        }

        if (_pendingLocationDiskOffset >= 0 &&
            string.Equals(_pendingLocationFileName, fileName, StringComparison.OrdinalIgnoreCase) &&
            fileLen < _liveReadMemoryOffset)
        {
            fileTruncated = true;
        }

        if (fileTruncated)
        {
            // Active file was truncated in place; reset transient parser/pending state so cursor never pins at 0.
            _parser.ResetSessionState();
            ClearPendingLocationTracking();
            _liveParserWarmupDone = true;
        }

        bool hasTrackedPendingForFile =
            _parser.HasPendingLocation &&
            _pendingLocationDiskOffset >= 0 &&
            _liveReadMemoryOffset >= _pendingLocationDiskOffset &&
            fileLen >= _liveReadMemoryOffset &&
            string.Equals(_pendingLocationFileName, fileName, StringComparison.OrdinalIgnoreCase);

        if (!hasTrackedPendingForFile)
        {
            ClearPendingLocationTracking();
        }

        long offset = hasTrackedPendingForFile ? _liveReadMemoryOffset : persistedOffset;

        if (persistedOffset > 0 && !_liveParserWarmupDone)
        {
            WarmUpLiveParserFromPrefix(latestFile, persistedOffset);
        }
        else
        {
            _liveParserWarmupDone = true;
        }

        if (!string.Equals(_cursor.FileName, fileName, StringComparison.OrdinalIgnoreCase))
        {
            _cursor.FileName = fileName;
            _cursor.ByteOffset = persistedOffset;
            cursorUpdated = true;
        }

        bool IsPendingTimedOut() =>
            _parser.HasPendingLocation &&
            (PendingLocationFlushDelay <= TimeSpan.Zero ||
             (_pendingLocationDetectedAtMonoMs > 0 &&
              (Environment.TickCount64 - _pendingLocationDetectedAtMonoMs) >= (long)PendingLocationFlushDelay.TotalMilliseconds));

        if (fileLen <= offset)
        {
            if (hasTrackedPendingForFile && IsPendingTimedOut())
            {
                GameLogEventItem? flushed = _parser.FlushPendingLocation();
                ClearPendingLocationTracking();
                int flushedCount = 0;
                if (flushed != null)
                {
                    EnqueueEventsBatch(new List<GameLogEventItem> { flushed });
                    _cursor.LastEventDt = flushed.CreatedAt;
                    flushedCount = 1;
                    stateMutated = true;
                }
                _cursor.FileName = fileName;
                _cursor.ByteOffset = offset;
                _cursor.FileOffsets[fileName] = offset;
                cursorUpdated = true;
                return flushedCount;
            }

            if (_cursor.ByteOffset != persistedOffset || !_cursor.FileOffsets.ContainsKey(fileName))
            {
                _cursor.ByteOffset = persistedOffset;
                _cursor.FileOffsets[fileName] = persistedOffset;
                cursorUpdated = true;
            }
            return 0;
        }

        long initialOffset = offset;
        List<(string Line, long LineStartOffset, long LineEndOffset)> completeLines;
        long endPosition;
        try
        {
            // When one or more oversized (>8 MiB) single noise lines are skipped (completeLines empty while endPosition advances),
            // advance past them and continue reading subsequent ready lines in the same poll cycle (bounded to 8 skips).
            int skippedOversized = 0;
            while (true)
            {
                completeLines = ReadCompleteLinesWithOffsets(latestFile, offset, out endPosition);
                if (completeLines.Count == 0 && endPosition > offset && endPosition < fileLen && skippedOversized < 8)
                {
                    offset = endPosition;
                    skippedOversized++;
                    continue;
                }
                break;
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to read active VRChat log {File}", fileName);
            return 0;
        }

        if (endPosition <= initialOffset)
        {
            // Even when a partial trailing line without '\n' is waiting, flush an expired pending Joining line
            // and advance the persisted cursor up to `initialOffset` (never past the incomplete line).
            if (hasTrackedPendingForFile && IsPendingTimedOut())
            {
                GameLogEventItem? flushed = _parser.FlushPendingLocation();
                ClearPendingLocationTracking();
                int flushedCount = 0;
                if (flushed != null)
                {
                    EnqueueEventsBatch(new List<GameLogEventItem> { flushed });
                    _cursor.LastEventDt = flushed.CreatedAt;
                    flushedCount = 1;
                    stateMutated = true;
                }
                _cursor.FileName = fileName;
                _cursor.ByteOffset = initialOffset;
                _cursor.FileOffsets[fileName] = initialOffset;
                cursorUpdated = true;
                return flushedCount;
            }
            return 0;
        }

        long safeDiskOffset = hasTrackedPendingForFile ? _pendingLocationDiskOffset : endPosition;
        var batch = new List<GameLogEventItem>();
        foreach ((string line, long lineStart, long lineEnd) in completeLines)
        {
            bool hadPendingBefore = _parser.HasPendingLocation;
            int batchCountBefore = batch.Count;
            ProcessLiveLine(line, batch, screenshots, ref stateMutated);
            bool hasPendingAfter = _parser.HasPendingLocation;

            if (!hasPendingAfter)
            {
                safeDiskOffset = lineEnd;
                ClearPendingLocationTracking();
            }
            else if (!hadPendingBefore || batch.Count > batchCountBefore)
            {
                // Keep the persisted cursor strictly BEFORE an un-emitted Joining line so an unexpected restart
                // replays and recovers the Location event instead of skipping past it.
                safeDiskOffset = lineStart;
                _pendingLocationFileName = fileName;
                _pendingLocationDiskOffset = lineStart;
                _pendingLocationDetectedAtMonoMs = Environment.TickCount64;
            }
        }

        if (completeLines.Count == 0 && !_parser.HasPendingLocation)
        {
            safeDiskOffset = endPosition;
        }

        if (IsPendingTimedOut())
        {
            GameLogEventItem? flushed = _parser.FlushPendingLocation();
            if (flushed != null)
            {
                batch.Add(flushed);
                _cursor.LastEventDt = flushed.CreatedAt;
                stateMutated = true;
            }
            safeDiskOffset = endPosition;
            ClearPendingLocationTracking();
        }
        else if (_parser.HasPendingLocation)
        {
            _liveReadMemoryOffset = endPosition;
        }

        if (batch.Count > 0)
        {
            EnqueueEventsBatch(batch);
        }

        _cursor.FileName = fileName;
        _cursor.ByteOffset = safeDiskOffset;
        _cursor.FileOffsets[fileName] = safeDiskOffset;
        cursorUpdated = true;

        return batch.Count;
    }

    private void PruneTrackedOffsets(List<FileInfo> existingFiles)
    {
        if (_cursor.FileOffsets.Count <= MaxTrackedLogFiles) return;
        var existingNames = new HashSet<string>(
            existingFiles.Select(f => f.Name).Where(n => !string.IsNullOrEmpty(n)),
            StringComparer.OrdinalIgnoreCase);
        foreach (string key in _cursor.FileOffsets.Keys.ToList())
        {
            if (_cursor.FileOffsets.Count <= MaxTrackedLogFiles) break;
            if (!existingNames.Contains(key) && !string.Equals(key, _cursor.FileName, StringComparison.OrdinalIgnoreCase))
            {
                _cursor.FileOffsets.Remove(key);
            }
        }
    }

    public void EnqueueEvent(GameLogEventItem item)
    {
        lock (_queue)
        {
            if (_queue.Count >= MaxOfflineQueueEntries)
            {
                int drop = _queue.Count - MaxOfflineQueueEntries + 1;
                _queue.RemoveRange(0, drop);
                _queueHeadSeq += drop;
            }
            _queue.Add(item);
            PersistQueueLocked();
        }
    }

    private void EnqueueEventsBatch(IReadOnlyList<GameLogEventItem> items)
    {
        if (items.Count == 0) return;
        lock (_queue)
        {
            _queue.AddRange(items);
            if (_queue.Count > MaxOfflineQueueEntries)
            {
                int drop = _queue.Count - MaxOfflineQueueEntries;
                _queue.RemoveRange(0, drop);
                _queueHeadSeq += drop;
            }
            PersistQueueLocked();
        }
    }

    internal void EnqueueBackfillEventsBatch(IReadOnlyList<GameLogEventItem> items)
    {
        if (items.Count == 0) return;
        lock (_queue)
        {
            _backfillQueue.AddRange(items);
            if (_backfillQueue.Count > MaxBackfillQueueEntries)
            {
                int drop = _backfillQueue.Count - MaxBackfillQueueEntries;
                _backfillQueue.RemoveRange(0, drop);
                _backfillHeadSeq += drop;
            }
            PersistBackfillQueueLocked();
        }
    }

    private void LoadPersistedState()
    {
        try
        {
            if (File.Exists(_cursorPath))
            {
                _cursorExistedOnLoad = true;
                string raw = File.ReadAllText(_cursorPath, Encoding.UTF8);
                var parsed = JsonConvert.DeserializeObject<LogCursorState>(raw);
                if (parsed != null)
                {
                    _cursor = parsed;
                    _cursor.FileOffsets = _cursor.FileOffsets != null
                        ? new Dictionary<string, long>(_cursor.FileOffsets, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    // Migrate legacy single-file cursor.json cleanly without re-reading the active file.
                    if (!string.IsNullOrWhiteSpace(_cursor.FileName) && !_cursor.FileOffsets.ContainsKey(_cursor.FileName))
                    {
                        _cursor.FileOffsets[_cursor.FileName] = _cursor.ByteOffset;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to read log cursor state; starting fresh.");
        }

        LoadPersistedQueueFile(_retryPath, _retries, "retry queue");
        LoadPersistedQueueFile(_queuePath, _queue, "offline queue");
        LoadPersistedQueueFile(_backfillQueuePath, _backfillQueue, "backfill queue");
    }

    internal int PendingCount(string destination, bool runnableOnly = false)
    {
        lock (_queue)
        {
            return _queue.Count + _backfillQueue.Count +
                _retries.Count(r => r.Destination == destination && (!runnableOnly || !r.Oversized));
        }
    }

    // Snapshot once per cycle so a new failure cannot be retried in the same cycle.
    internal FailedUpload[] PendingRetries(string destination, int limit)
    {
        lock (_queue)
        {
            return _retries.Where(r => r.Destination == destination && !r.Oversized && r.Event != null).Take(limit).ToArray();
        }
    }

    internal void DeferUpload(string destination, List<GameLogEventItem> batch, long receipt, bool oversized = false)
    {
        lock (_queue)
        {
            // Persist before acknowledging. A crash between files can cause a duplicate, never a lost event.
            int start = _retries.Count;
            foreach (var item in batch) _retries.Add(new FailedUpload(destination, item, 1, oversized));
            if (!PersistQueueFileLocked(_retryPath, _retries, "retry queue"))
            {
                _retries.RemoveRange(start, batch.Count);
                throw new IOException("Failed to save upload retries. Original queue retained.");
            }
            AcknowledgeBatch(batch.Count, receipt);
        }
    }

    internal void FinishRetry(FailedUpload retry, bool accepted, bool oversized = false)
    {
        lock (_queue)
        {
            int index = _retries.FindIndex(item => ReferenceEquals(item, retry));
            if (index < 0) return;
            _retries.RemoveAt(index);
            if (!accepted) _retries.Add(retry with { Attempts = retry.Attempts + 1, Oversized = oversized });
            if (!PersistQueueFileLocked(_retryPath, _retries, "retry queue"))
            {
                if (!accepted) _retries.RemoveAt(_retries.Count - 1);
                _retries.Insert(index, retry);
                throw new IOException("Failed to update upload retries.");
            }
        }
    }

    private static void LoadPersistedQueueFile<T>(string path, List<T> target, string label)
    {
        try
        {
            if (File.Exists(path))
            {
                int corruptedLines = 0;
                foreach (string line in File.ReadLines(path, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var item = JsonConvert.DeserializeObject<T>(line);
                        if (item != null)
                        {
                            target.Add(item);
                        }
                    }
                    catch
                    {
                        corruptedLines++;
                    }
                }
                if (corruptedLines > 0)
                {
                    Log.Warn("Skipped {Count} corrupted line(s) while loading {Label}; recovered {Valid} valid event(s).", corruptedLines, label, target.Count);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to read {Label}; starting empty.", label);
        }
    }

    private void SaveCursor()
    {
        string tmp = $"{_cursorPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tmp, JsonConvert.SerializeObject(_cursor, Formatting.Indented), Encoding.UTF8);
            File.Move(tmp, _cursorPath, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to persist log cursor.");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
        }
    }

    private void PersistQueueLocked()
    {
        PersistQueueFileLocked(_queuePath, _queue, "offline queue");
    }

    private void PersistBackfillQueueLocked()
    {
        PersistQueueFileLocked(_backfillQueuePath, _backfillQueue, "backfill queue");
    }

    private static bool PersistQueueFileLocked<T>(string targetPath, List<T> items, string label)
    {
        string tmp = $"{targetPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var sw = new StreamWriter(tmp, append: false, Encoding.UTF8))
            {
                foreach (var item in items)
                {
                    sw.WriteLine(JsonConvert.SerializeObject(item));
                }
            }
            File.Move(tmp, targetPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(ex, "Failed to persist event queue. Entries={Count}", items.Count);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
            return false;
        }
    }
}
