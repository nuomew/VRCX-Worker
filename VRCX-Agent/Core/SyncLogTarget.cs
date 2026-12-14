using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using NLog;
using NLog.Config;
using NLog.Targets;

namespace VRCX.Agent.Core;

/// <summary>One retention budget for the sync executable's runtime, transfer and failure logs.</summary>
internal sealed class SyncLogTarget : Target
{
    internal const long FileLimit = 50L * 1024 * 1024;
    internal const long TotalLimit = 500L * 1024 * 1024;
    private static readonly string[] Folders = { "runtime", "sync", "failures" };
    private static readonly Regex OwnedName = new(@"^vrcxd-[0-9]{4}-[0-9]{2}-[0-9]{2}-[0-9]{6}\.log\z", RegexOptions.CultureInvariant);
    private static readonly Regex Field = new(@"\{\w+\}", RegexOptions.CultureInvariant);
    private readonly string _root;

    internal SyncLogTarget(string root)
    {
        Name = "syncFiles";
        _root = root;
    }

    internal static void Start()
    {
        var config = new LoggingConfiguration();
        config.AddRule(LogLevel.Debug, LogLevel.Fatal, new SyncLogTarget(Path.Combine(AppContext.BaseDirectory, "logs")), "VRCX.*");
        LogManager.Configuration = config;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogManager.GetLogger("VRCX.Runtime").Fatal(args.ExceptionObject as Exception, "Unhandled application failure.");
        LogManager.GetLogger("VRCX.Runtime").Info("Application started. PID={Pid}", Environment.ProcessId);
    }

    internal static void Stop()
    {
        LogManager.GetLogger("VRCX.Runtime").Info("Application stopped. PID={Pid}", Environment.ProcessId);
        LogManager.Shutdown();
    }

    protected override void Write(LogEventInfo entry)
    {
        if (entry.Level < LogLevel.Info && entry.Exception == null) return;
        // Log only source templates and numeric state. Remote errors, paths, URLs and exception
        // messages can carry credentials, player names or chat content.
        int index = 0;
        string message = Field.Replace(entry.Message ?? "", _ =>
        {
            object? value = index < entry.Parameters?.Length ? entry.Parameters[index++] : null;
            return value switch
            {
                int or long or uint or ulong or bool => Convert.ToString(value, CultureInfo.InvariantCulture)!,
                DateTimeOffset date => date.ToString("O", CultureInfo.InvariantCulture),
                _ => "[redacted]"
            };
        });
        string error = entry.Exception == null ? "" : $" error={entry.Exception.GetType().Name}";
        if (entry.Exception is HttpRequestException { StatusCode: { } status }) error += $" HTTP={(int)status}";
        if (entry.Exception is { } ex)
        {
            var cause = ex.GetBaseException();
            error += $" cause={cause.GetType().Name} hresult=0x{cause.HResult:X8}";
            if (ex is SyncRequestException request) error += $" reason={request.Reason} cfRay={request.Ray}";
            else if (ex is HttpRequestException http)
                error += $" reason={http.StatusCode?.ToString() ?? http.HttpRequestError.ToString()}";
            else if (ex is TimeoutException || cause is TimeoutException) error += " reason=Timeout";
            else if (ex is OperationCanceledException) error += " reason=CancelledOrTimedOut";
            else if (ex is InvalidDataException) error += " reason=InvalidData";
            else if (ex is Newtonsoft.Json.JsonException) error += " reason=MalformedJson";
            else if (ex is UnauthorizedAccessException) error += " reason=AccessDenied";
            else if (ex is IOException io)
            {
                int code = io.HResult & 0xffff;
                string reason = code switch
                {
                    2 or 3 => "PathNotFound",
                    32 or 33 => "FileLocked",
                    39 or 112 => "DiskFull",
                    206 => "PathTooLong",
                    _ => "IOFailure"
                };
                error += $" reason={reason} ioCode={code}";
            }
            if (cause is System.Net.Sockets.SocketException socket) error += $" socket={socket.SocketErrorCode}";
            if (cause.TargetSite is { } site) error += $" method={site.DeclaringType?.Name}.{site.Name}";
        }
        string folder = entry.Level >= LogLevel.Warn || entry.Exception != null
            ? "failures"
            : entry.LoggerName == "VRCX.Sync" ? "sync" : "runtime";
        DateTimeOffset now = new(entry.TimeStamp);
        string line = FormattableString.Invariant($"{now:O} | {entry.Level} | {AppDomain.CurrentDomain.FriendlyName} | {entry.LoggerName} | {message}{error}\n");
        Append(folder, now, Encoding.UTF8.GetBytes(line));
    }

    private void Append(string folder, DateTimeOffset now, byte[] bytes)
    {
        if (bytes.LongLength > FileLimit) return;
        // A one-shot sync can overlap the tray process. Serialize selection, eviction and append.
        using var gate = new Mutex(false, @"Local\VRCXD.SyncLogFiles");
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(2))) return;
        }
        catch (AbandonedMutexException) { /* The previous process exited while writing. Rescan below. */ }
        try
        {
            if (Directory.CreateDirectory(_root).Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
            var files = new List<FileInfo>();
            foreach (string name in Folders)
            {
                var directory = new DirectoryInfo(Path.Combine(_root, name));
                if (name == folder) directory.Create();
                if (!directory.Exists) continue;
                if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                foreach (var file in directory.EnumerateFiles("vrcxd-*.log"))
                {
                    if (!OwnedName.IsMatch(file.Name)) continue;
                    if (file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
                    files.Add(file);
                }
            }

            string path = Path.Combine(_root, folder);
            string prefix = "vrcxd-" + now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "-";
            var tail = files.Where(f => f.DirectoryName == path && f.Name.StartsWith(prefix, StringComparison.Ordinal))
                .MaxBy(f => f.Name, StringComparer.Ordinal);
            int part = tail == null ? 1 : int.Parse(tail.Name.AsSpan(prefix.Length, 6), CultureInfo.InvariantCulture);
            if (tail != null && tail.Length + bytes.Length > FileLimit) part++;
            if (part > 999999) return;
            string destination = Path.Combine(path, prefix + part.ToString("D6", CultureInfo.InvariantCulture) + ".log");
            long total = files.Sum(f => f.Length) + bytes.Length;
            foreach (var file in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= TotalLimit) break;
                if (file.FullName == destination) continue;
                long size = file.Length;
                try
                {
                    file.Delete();
                    total -= size;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // If a viewer holds this file, keep it in the budget and try the next oldest.
                }
            }
            if (total > TotalLimit) return;
            using var stream = new FileStream(destination, FileMode.Append, FileAccess.Write, FileShare.Read);
            if (stream.Length + bytes.LongLength > FileLimit) return;
            stream.Write(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only install or a locked log must never interrupt a sync cycle.
        }
        finally
        {
            gate.ReleaseMutex();
        }
    }
}
