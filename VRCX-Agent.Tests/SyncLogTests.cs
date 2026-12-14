using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using NLog;
using NLog.Config;
using VRCX.Agent.Core;
using Xunit;

namespace VRCX.Agent.Tests;

public sealed class SyncLogTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("vrcxd-logs-").FullName;
    private readonly LogFactory _factory = new() { ThrowExceptions = true };

    public SyncLogTests()
    {
        var config = new LoggingConfiguration(_factory);
        config.AddRule(LogLevel.Debug, LogLevel.Fatal, new SyncLogTarget(_root), "VRCX.*");
        _factory.Configuration = config;
    }

    [Fact]
    public void RoutesFailuresAndKeepsOnlySafeDiagnostics()
    {
        var sync = _factory.GetLogger("VRCX.Sync");
        _factory.GetLogger("VRCX.Runtime").Info("Application started.");
        sync.Info("Batch sent={Count} skipped={Skipped}", 7, 2);
        sync.Warn(new HttpRequestException("private response", null, HttpStatusCode.InsufficientStorage),
            "Upload failed for {Path} queued={Queued}", "private path\nsecond line", 5);
        string Read(string directory) => File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, directory))));
        Assert.Contains("Application started.", Read("runtime"));
        Assert.Contains("sent=7 skipped=2", Read("sync"));
        string failure = Read("failures");
        Assert.Contains("Upload failed", failure);
        Assert.Contains("queued=5", failure);
        Assert.Contains("HttpRequestException HTTP=507", failure);
        Assert.DoesNotContain("private", failure);
        Assert.Single(failure.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData(503, "upstream unavailable", "ServiceUnavailable")]
    [InlineData(503, "Error 1102", "WorkerResourceLimit1102")]
    [InlineData(503, "STORAGE_READ_ONLY", "StorageReadOnly")]
    [InlineData(503, "STORAGE_UNAVAILABLE", "StorageUnavailable")]
    [InlineData(503, "request 1102 unavailable", "ServiceUnavailable")]
    [InlineData(503, "exceededCpu", "WorkerCpuLimit")]
    [InlineData(429, "slow down", "RateLimited")]
    [InlineData(403, "forbidden", "PermissionDenied")]
    public void FailureReasonAndRayAreLoggedWithoutRemoteText(int status, string body, string reason)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        response.Headers.Add("CF-Ray", "0123456789abcdef-NRT");
        var log = _factory.GetLogger("VRCX.Sync");
        log.Warn(new SyncRequestException(response, body + " private details"), "Upload failed. Bytes={Bytes}", 235);
        var line = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "failures"))));
        Assert.Contains($"HTTP={status}", line);
        Assert.Contains($"reason={reason} cfRay=0123456789abcdef-NRT", line);
        Assert.Contains("Bytes=235", line);
        Assert.DoesNotContain("private", line);
    }

    [Fact]
    public void CommandFailureLogsOnlyAllowedActionAndLocalReason()
    {
        var log = _factory.GetLogger("VRCX.Sync");
        var result = new CommandExecutionResult { Message = "Could not locate VRChat.exe private path" };
        log.Warn(result.FailureSummary("launch_vrc"));
        result.Message = "private reply";
        log.Warn(result.FailureSummary("private action"));
        string failures = File.ReadAllText(Assert.Single(Directory.GetFiles(Path.Combine(_root, "failures"))));
        Assert.Contains("Action=launch_vrc reason=ExecutableMissing", failures);
        Assert.Contains("Action=unknown reason=ActionRejected", failures);
        Assert.DoesNotContain("private", failures);
    }

    [Fact]
    public void RollsBeforeAFullUtf8RecordAndStartsANewDay()
    {
        var logger = _factory.GetLogger("VRCX.Sync");
        var date = new DateTime(2026, 12, 14, 23, 59, 59, DateTimeKind.Local);
        void Write(DateTime at) => logger.Log(new LogEventInfo(LogLevel.Info, logger.Name, "测试") { TimeStamp = at });
        Write(date);
        string dir = Path.Combine(_root, "sync");
        string first = Path.Combine(dir, "vrcxd-2026-12-14-000001.log");
        long recordSize = new FileInfo(first).Length;
        using (var file = File.OpenWrite(first)) file.SetLength(50L * 1024 * 1024 - recordSize);
        Write(date);
        Assert.Equal(50L * 1024 * 1024, new FileInfo(first).Length);
        Write(date);
        Write(date.AddSeconds(1));
        Assert.Equal(recordSize, new FileInfo(Path.Combine(dir, "vrcxd-2026-12-14-000002.log")).Length);
        Assert.Equal(recordSize, new FileInfo(Path.Combine(dir, "vrcxd-2026-12-15-000001.log")).Length);
        Assert.Equal(50L * 1024 * 1024, new FileInfo(first).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EvictsOldestAcrossAllFoldersAndPreservesUnrelatedFiles(bool lockOldest)
    {
        string[] folders = { "failures", "runtime", "sync" };
        var files = Enumerable.Range(1, 10).Select(i =>
        {
            string dir = Directory.CreateDirectory(Path.Combine(_root, folders[(i - 1) % 3])).FullName;
            string path = Path.Combine(dir, $"vrcxd-2025-01-{i:D2}-000001.log");
            using (var file = File.Create(path)) file.SetLength(50L * 1024 * 1024);
            File.SetLastWriteTimeUtc(path, new DateTime(2025, 1, i, 0, 0, 0, DateTimeKind.Utc));
            return path;
        }).ToArray();
        string unrelated = Path.Combine(_root, "failures", "vrcxd-manual.log");
        File.WriteAllText(unrelated, "keep");
        File.SetLastWriteTimeUtc(unrelated, DateTime.UnixEpoch);
        using var held = lockOldest && OperatingSystem.IsWindows() ? File.OpenRead(files[0]) : null;
        _factory.GetLogger("VRCX.Sync").Info("Sync started.");
        int removed = held == null ? 0 : 1;
        Assert.False(File.Exists(files[removed]));
        Assert.All(files.Where((_, i) => i != removed), f => Assert.True(File.Exists(f)));
        Assert.Equal("keep", File.ReadAllText(unrelated));
        var remaining = new DirectoryInfo(_root).EnumerateFiles("*.log", SearchOption.AllDirectories);
        Assert.InRange(remaining.Sum(f => f.Length), 450L * 1024 * 1024 + 5, 500L * 1024 * 1024);
    }

    [Fact]
    public void RecoversAfterBlockedDirectoryAndCapturesPersistenceExceptions()
    {
        var logger = _factory.GetLogger("VRCX.Agent.Core.LogTailCollector");
        string dir = Path.Combine(_root, "failures");
        File.WriteAllText(dir, "blocked");
        logger.Warn("First failed write.");
        Assert.Equal("blocked", File.ReadAllText(dir));
        File.Delete(dir);
        logger.Debug(new IOException("private location"), "Failed to persist log cursor.");
        string line = File.ReadAllText(Assert.Single(Directory.GetFiles(dir)));
        Assert.Contains("Failed to persist log cursor.", line);
        Assert.Contains("IOException", line);
        Assert.DoesNotContain("private", line);
    }

    [Fact]
    public void ConcurrentWritersPreserveCompleteRecords()
    {
        var logger = _factory.GetLogger("VRCX.Sync");
        Parallel.For(0, 64, i => logger.Info("Sync batch={Batch}", i));
        string file = Assert.Single(Directory.GetFiles(Path.Combine(_root, "sync")));
        var ids = File.ReadLines(file).Select(line => int.Parse(line.Split("batch=")[1])).OrderBy(id => id);
        Assert.Equal(Enumerable.Range(0, 64), ids);
    }

    public void Dispose()
    {
        _factory.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
