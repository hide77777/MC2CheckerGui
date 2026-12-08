using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace MC2CheckerGui.Services;

/// <summary>非同期チャネル書き込みと末尾バッファ高速置換を備えた日別ログ管理サービス。</summary>
public static class LogFileService
{
    public const int LogRetentionDays = 30;

    private enum LogOpKind : byte { Append, ReplaceLast, DeleteAll }
    private readonly record struct LogWriteOp(LogOpKind Kind, string Text, DateTime Timestamp);

    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly Lock IoLock = new();
    private static readonly Channel<LogWriteOp> WriteChannel = Channel.CreateUnbounded<LogWriteOp>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private static string? _lastAppendedFilePath;
    private static readonly Task WriterTask = Task.Run(ProcessWriteQueueAsync);

    /// <summary>保持期限外の古いログを削除しつつ、新しいファイルから最大 maxLines 行だけ読み込む。</summary>
    public static Task<List<string>> CleanupAndLoadRecentLinesAsync(int maxLines, int retentionDays = LogRetentionDays)
        => Task.Run(() => CleanupAndLoadRecentLinesCore(maxLines, retentionDays));

    private static List<string> CleanupAndLoadRecentLinesCore(int maxLines, int retentionDays)
    {
        lock (IoLock)
        {
            var result = new List<string>();
            try
            {
                if (!Directory.Exists(SettingsService.LogsDir)) return result;

                var cutoffDate = DateTime.Today.AddDays(-retentionDays);
                var validFiles = new List<(DateTime Date, string Path)>();

                foreach (var file in Directory.GetFiles(SettingsService.LogsDir, "*.log"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (!DateTime.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate))
                        continue;

                    if (fileDate.Date < cutoffDate)
                    {
                        try { File.Delete(file); } catch { }
                    }
                    else
                    {
                        validFiles.Add((fileDate.Date, file));
                    }
                }

                if (validFiles.Count == 0) return result;

                // 新しい日付から逆順に読み込み、必要な行数に達した時点で古いファイルの I/O を打ち切る
                var chunks = new List<List<string>>();
                int collected = 0;
                foreach (var (_, path) in validFiles.OrderByDescending(x => x.Date))
                {
                    try
                    {
                        var fileLines = new List<string>();
                        foreach (var line in File.ReadLines(path, Encoding.UTF8))
                        {
                            if (!string.IsNullOrEmpty(line))
                                fileLines.Add(line);
                        }
                        if (fileLines.Count == 0) continue;

                        int remaining = maxLines - collected;
                        if (fileLines.Count > remaining)
                        {
                            chunks.Add(fileLines.GetRange(fileLines.Count - remaining, remaining));
                            collected = maxLines;
                            break;
                        }

                        chunks.Add(fileLines);
                        collected += fileLines.Count;
                    }
                    catch { }
                }

                result.Capacity = collected;
                for (int i = chunks.Count - 1; i >= 0; i--)
                    result.AddRange(chunks[i]);
            }
            catch { }

            return result;
        }
    }

    /// <summary>UI スレッドをブロックせず日別ログへ 1 行追記をキュー投入する。</summary>
    public static void EnqueueAppendLine(string line)
        => WriteChannel.Writer.TryWrite(new LogWriteOp(LogOpKind.Append, line, DateTime.Now));

    /// <summary>UI スレッドをブロックせず最終ログ行の置換をキュー投入する。</summary>
    public static void EnqueueReplaceLastLine(string updatedLine)
        => WriteChannel.Writer.TryWrite(new LogWriteOp(LogOpKind.ReplaceLast, updatedLine, DateTime.Now));

    /// <summary>すべてのログファイルの削除をキュー投入する。</summary>
    public static void EnqueueDeleteAll()
        => WriteChannel.Writer.TryWrite(new LogWriteOp(LogOpKind.DeleteAll, "", DateTime.Now));

    /// <summary>致命的例外など即時永続化が必要な場合に同期追記する。</summary>
    public static void AppendLineImmediate(string line)
    {
        lock (IoLock)
            WriteAppendLineCore(line, DateTime.Now);
    }

    /// <summary>終了時に未処理のログ書き込みキューをフラッシュして待機する。</summary>
    public static void FlushOnShutdown()
    {
        WriteChannel.Writer.TryComplete();
        try { WriterTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
    }

    private static async Task ProcessWriteQueueAsync()
    {
        var reader = WriteChannel.Reader;
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (reader.TryRead(out var op))
            {
                lock (IoLock)
                {
                    switch (op.Kind)
                    {
                        case LogOpKind.Append:
                            WriteAppendLineCore(op.Text, op.Timestamp);
                            break;
                        case LogOpKind.ReplaceLast:
                            ReplaceLastLineCore(op.Text, op.Timestamp);
                            break;
                        case LogOpKind.DeleteAll:
                            DeleteAllCore();
                            break;
                    }
                }
            }
        }
    }

    private static void WriteAppendLineCore(string line, DateTime ts)
    {
        try
        {
            Directory.CreateDirectory(SettingsService.LogsDir);
            string filePath = Path.Combine(SettingsService.LogsDir, $"{ts:yyyy-MM-dd}.log");
            File.AppendAllText(filePath, line + Environment.NewLine, Utf8NoBom);
            _lastAppendedFilePath = filePath;
        }
        catch { }
    }

    /// <summary>ファイル末尾からバッファ単位で後方スキャンし、最終行のみ高速置換する。</summary>
    private static void ReplaceLastLineCore(string updatedLine, DateTime ts)
    {
        try
        {
            string filePath = _lastAppendedFilePath ?? Path.Combine(SettingsService.LogsDir, $"{ts:yyyy-MM-dd}.log");
            if (!File.Exists(filePath)) return;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            long length = fs.Length;
            if (length == 0) return;

            const int chunkSize = 8192;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                long endPos = length;
                bool skippedTrailingNewlines = false;
                long lineStart = 0;
                bool found = false;

                while (endPos > 0 && !found)
                {
                    int toRead = (int)Math.Min(chunkSize, endPos);
                    long readStart = endPos - toRead;
                    fs.Position = readStart;

                    int readTotal = 0;
                    while (readTotal < toRead)
                    {
                        int n = fs.Read(buffer, readTotal, toRead - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }

                    for (int i = readTotal - 1; i >= 0; i--)
                    {
                        byte b = buffer[i];
                        if (!skippedTrailingNewlines)
                        {
                            if (b is (byte)'\r' or (byte)'\n') continue;
                            skippedTrailingNewlines = true;
                        }

                        if (b == (byte)'\n')
                        {
                            lineStart = readStart + i + 1;
                            found = true;
                            break;
                        }
                    }

                    endPos = readStart;
                }

                fs.SetLength(lineStart);
                fs.Position = lineStart;
                byte[] bytes = Utf8NoBom.GetBytes(updatedLine + Environment.NewLine);
                fs.Write(bytes);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch { }
    }

    private static void DeleteAllCore()
    {
        try
        {
            _lastAppendedFilePath = null;
            if (!Directory.Exists(SettingsService.LogsDir)) return;
            foreach (var file in Directory.GetFiles(SettingsService.LogsDir, "*.log"))
            {
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }
}

