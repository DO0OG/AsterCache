using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace AsterCache.Core.Trace;

public enum ReadProcessAttribution : byte
{
    Unknown = 0,
    GameTree = 1,
    Other = 2,
}

/// 완료 시각은 입출력 관찰 시작 기준 마이크로초입니다. 배열에 미리 담기므로 참조 필드는 두지 않습니다.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 40)]
public readonly record struct PerReadDiskRead(
    long CompletionSessionUs,
    long DiskOffset,
    uint DiskNumber,
    uint Length,
    uint LatencyUs,
    uint IrpFlags,
    ReadProcessAttribution Process);

/// 추적 세션이 끝난 뒤의 개별 디스크 읽기 완료입니다.
public sealed record PerReadDiskReadSnapshot(
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset EndedAtUtc,
    IReadOnlyList<PerReadDiskRead> Reads,
    long DroppedReads);

public readonly record struct PerReadDiskReadRow(
    long CompletionUs,
    long Offset,
    uint RequestNumber,
    uint DiskNumber,
    uint FileNumber,
    uint Length,
    uint LatencyUs,
    uint Flags);

public sealed record PerReadDiskReadLog(
    string SessionId,
    DateTimeOffset PlayStartedAtUtc,
    long ObservationStartedUs,
    long ObservationEndedUs,
    ulong MissingReads,
    ulong TruncatedRecords,
    IReadOnlyList<string> Files,
    IReadOnlyList<PerReadDiskReadRow> Records);

/// 플레이별 물리 디스크 읽기 완료를 이진 파일로 저장하고 읽습니다.
public static class PerReadDiskReadLogStore
{
    public const int Version = 1;
    public const int HeaderSize = 96;
    public const int RecordSize = 40;
    public const int MaxFileBytes = 20 * 1024 * 1024;
    public const int MaxBufferedBytes = 16 * 1024 * 1024;
    public const int MaxBufferedReads = MaxBufferedBytes / RecordSize;
    public const int RetainedRunFiles = 8;
    public const uint IrpFlagsMask = 0x3fff_ffff;
    public const uint GameProcessFlag = 0x4000_0000;
    public const uint OtherProcessFlag = 0x8000_0000;

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ACRREAD1");
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private const string Suffix = ".reads.bin";

    public static string RunPath(string runPath) => runPath + Suffix;

    public static void WriteForRun(string runPath, PerReadDiskReadSnapshot snapshot, string sessionId, DateTimeOffset playStartedAtUtc,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout) =>
        WriteForRun(runPath, snapshot, sessionId, playStartedAtUtc, allowedRoots, layout, MaxFileBytes);

    internal static void WriteForRun(string runPath, PerReadDiskReadSnapshot snapshot, string sessionId, DateTimeOffset playStartedAtUtc,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, int maxFileBytes)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(allowedRoots);
        if (!Guid.TryParseExact(sessionId, "N", out Guid sessionGuid))
        {
            throw new ArgumentException("A play session ID must be a 32-character GUID.", nameof(sessionId));
        }

        if (maxFileBytes < HeaderSize)
        {
            throw new ArgumentOutOfRangeException(nameof(maxFileBytes));
        }

        string path = RunPath(runPath);
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        long tableBytes = HeaderSize;
        int[] fileNumbers = layout is null ? [] : FileNumbers(layout, allowedRoots, maxFileBytes, out tableBytes);
        int fileCount = 0;
        if (layout is not null)
        {
            foreach (int number in fileNumbers)
            {
                fileCount = Math.Max(fileCount, number);
            }
        }

        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                WriteHeader(writer, sessionGuid.ToString("N"), playStartedAtUtc, RelativeUs(snapshot.ObservedAtUtc, playStartedAtUtc),
                    RelativeUs(snapshot.EndedAtUtc, playStartedAtUtc), (ulong)Math.Max(0, snapshot.DroppedReads), 0, (uint)fileCount, 0);
                if (layout is not null)
                {
                    for (int i = 0; i < fileNumbers.Length; i++)
                    {
                        if (fileNumbers[i] == 0)
                        {
                            continue;
                        }

                        byte[] pathBytes = Utf8.GetBytes(layout.Files[i].Path);
                        writer.Write((uint)pathBytes.Length);
                        writer.Write(pathBytes);
                    }
                }

                if (stream.Position != tableBytes)
                {
                    throw new InvalidDataException("The per-read log file table size is inconsistent.");
                }

                long maxRows = Math.Max(0, (maxFileBytes - stream.Position) / RecordSize);
                uint writtenRows = 0;
                ulong truncatedRows = 0;
                Dictionary<uint, IoReadLayoutRange[]> rangesByDisk = RangesByDisk(layout);
                uint requestNumber = 0;
                long originOffsetUs = RelativeUs(snapshot.ObservedAtUtc, playStartedAtUtc);
                for (int i = 0; i < snapshot.Reads.Count; i++)
                {
                    requestNumber++;
                    PerReadDiskRead read = snapshot.Reads[i];
                    WriteRequest(writer, read, requestNumber, AddSaturated(read.CompletionSessionUs, originOffsetUs), rangesByDisk,
                        fileNumbers, maxRows, ref writtenRows, ref truncatedRows);
                }

                stream.Position = 0;
                WriteHeader(writer, sessionGuid.ToString("N"), playStartedAtUtc, RelativeUs(snapshot.ObservedAtUtc, playStartedAtUtc),
                    RelativeUs(snapshot.EndedAtUtc, playStartedAtUtc), (ulong)Math.Max(0, snapshot.DroppedReads), truncatedRows, (uint)fileCount, writtenRows);
                stream.Flush(flushToDisk: true);
                if (stream.Length > maxFileBytes || stream.Length != tableBytes + (long)writtenRows * RecordSize)
                {
                    throw new InvalidDataException("The per-read log exceeded its size limit.");
                }
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 임시 파일 정리가 안 되어도 기존 기록은 보존합니다.
            }

            throw;
        }
    }

    public static PerReadDiskReadLog Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        if (stream.Length < HeaderSize || stream.Length > MaxFileBytes)
        {
            throw new InvalidDataException("The per-read log size is invalid.");
        }

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(Magic.Length).SequenceEqual(Magic) || reader.ReadUInt32() != Version || reader.ReadUInt32() != HeaderSize)
        {
            throw new InvalidDataException("The per-read log header is not supported.");
        }

        string sessionId = Encoding.ASCII.GetString(reader.ReadBytes(32));
        if (!Guid.TryParseExact(sessionId, "N", out Guid sessionGuid))
        {
            throw new InvalidDataException("The per-read log session ID is invalid.");
        }

        long playStartedTicks = reader.ReadInt64();
        long observationStartedUs = reader.ReadInt64();
        long observationEndedUs = reader.ReadInt64();
        ulong missingReads = reader.ReadUInt64();
        ulong truncatedRecords = reader.ReadUInt64();
        uint fileCount = reader.ReadUInt32();
        uint recordCount = reader.ReadUInt32();
        if (playStartedTicks < DateTime.MinValue.Ticks || playStartedTicks > DateTime.MaxValue.Ticks
            || fileCount > (stream.Length - HeaderSize) / sizeof(uint)
            || recordCount > (stream.Length - HeaderSize) / RecordSize)
        {
            throw new InvalidDataException("The per-read log counts are invalid.");
        }

        var files = new List<string>((int)fileCount);
        for (uint i = 0; i < fileCount; i++)
        {
            uint byteCount = reader.ReadUInt32();
            if (byteCount > stream.Length - stream.Position)
            {
                throw new InvalidDataException("The per-read log file table is truncated.");
            }

            files.Add(Utf8.GetString(reader.ReadBytes((int)byteCount)));
        }

        long expectedLength = stream.Position + (long)recordCount * RecordSize;
        if (expectedLength != stream.Length)
        {
            throw new InvalidDataException("The per-read log record table is truncated or has trailing data.");
        }

        var records = new List<PerReadDiskReadRow>((int)recordCount);
        for (uint i = 0; i < recordCount; i++)
        {
            var row = new PerReadDiskReadRow(reader.ReadInt64(), reader.ReadInt64(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(),
                reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32());
            if (row.FileNumber > fileCount)
            {
                throw new InvalidDataException("A per-read record references an unknown file.");
            }

            records.Add(row);
        }

        return new PerReadDiskReadLog(sessionGuid.ToString("N"), new DateTimeOffset(playStartedTicks, TimeSpan.Zero), observationStartedUs,
            observationEndedUs, missingReads, truncatedRecords, files, records);
    }

    public static void KeepRecentForGame(string rawTracePath)
    {
        string fullRaw = Path.GetFullPath(rawTracePath);
        string directory = Path.GetDirectoryName(fullRaw)!;
        string fileName = Path.GetFileName(fullRaw);
        if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string prefix = fileName[..^".json".Length] + ".run";
        const string suffix = ".json" + Suffix;
        var sidecars = new List<(int Run, string Path)>();
        foreach (string candidate in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(candidate);
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string digits = name[prefix.Length..^suffix.Length];
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out int run) && run > 0)
            {
                sidecars.Add((run, candidate));
            }
        }

        foreach ((int _, string oldPath) in sidecars.OrderByDescending(x => x.Run).Skip(RetainedRunFiles))
        {
            File.Delete(oldPath);
        }
    }

    public static ReadProcessAttribution ProcessOf(uint flags) => ((flags >> 30) & 0x3) switch
    {
        1 => ReadProcessAttribution.GameTree,
        2 => ReadProcessAttribution.Other,
        _ => ReadProcessAttribution.Unknown,
    };

    public static uint IrpFlagsOf(uint flags) => flags & IrpFlagsMask;

    private static int[] FileNumbers(IoReadLayout layout, IReadOnlyCollection<string> roots, int maxFileBytes, out long tableBytes)
    {
        var fileNumbers = new int[layout.Files.Count];
        string[] normalizedRoots = roots.Select(FullPathOrNull).Where(root => root is not null).Select(root => root!).ToArray();
        tableBytes = HeaderSize;
        int nextNumber = 1;
        for (int i = 0; i < layout.Files.Count; i++)
        {
            string path = layout.Files[i].Path;
            string? fullPath = FullPathOrNull(path);
            if (fullPath is null || !UnderRoots(fullPath, normalizedRoots))
            {
                continue;
            }

            int byteCount;
            try
            {
                byteCount = Utf8.GetByteCount(path);
            }
            catch (EncoderFallbackException)
            {
                continue;
            }

            long nextBytes = tableBytes + sizeof(uint) + (long)byteCount;
            if (nextBytes + RecordSize > maxFileBytes)
            {
                break;
            }

            fileNumbers[i] = nextNumber++;
            tableBytes = nextBytes;
        }

        return fileNumbers;
    }

    private static string? FullPathOrNull(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool UnderRoots(string path, IReadOnlyList<string> roots)
    {
        foreach (string root in roots)
        {
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static Dictionary<uint, IoReadLayoutRange[]> RangesByDisk(IoReadLayout? layout) => layout is null
        ? []
        : layout.Ranges.Where(r => r.Length > 0 && r.DiskOffset >= 0 && r.DiskOffset <= long.MaxValue - r.Length
                && r.FileOffset >= 0 && r.FileOffset <= long.MaxValue - r.Length)
            .GroupBy(r => r.DiskNumber)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.DiskOffset).ToArray());

    private static void WriteRequest(BinaryWriter writer, PerReadDiskRead read, uint requestNumber, long completionUs,
        IReadOnlyDictionary<uint, IoReadLayoutRange[]> rangesByDisk, IReadOnlyList<int> fileNumbers, long maxRows,
        ref uint writtenRows, ref ulong truncatedRows)
    {
        uint flags = EncodeFlags(read);
        if (read.Length == 0 || read.DiskOffset < 0 || read.DiskOffset > long.MaxValue - read.Length
            || !rangesByDisk.TryGetValue(read.DiskNumber, out IoReadLayoutRange[]? ranges))
        {
            WriteRow(writer, new PerReadDiskReadRow(completionUs, read.DiskOffset, requestNumber, read.DiskNumber, 0, read.Length, read.LatencyUs, flags),
                maxRows, ref writtenRows, ref truncatedRows);
            return;
        }

        long position = read.DiskOffset;
        long end = read.DiskOffset + read.Length;
        uint consumed = 0;
        while (position < end)
        {
            int index = LastAtOrBefore(ranges, position);
            bool inRange = index >= 0 && ranges[index].DiskOffset + ranges[index].Length > position;
            long next = index + 1 < ranges.Length ? ranges[index + 1].DiskOffset : long.MaxValue;
            long partEnd = inRange ? Math.Min(end, ranges[index].DiskOffset + ranges[index].Length) : Math.Min(end, next);
            if (partEnd <= position)
            {
                partEnd = end;
                inRange = false;
            }

            uint length = (uint)(partEnd - position);
            uint fileNumber = 0;
            long offset = position;
            if (inRange && ranges[index].FileNumber >= 0 && ranges[index].FileNumber < fileNumbers.Count
                && fileNumbers[ranges[index].FileNumber] > 0)
            {
                fileNumber = (uint)fileNumbers[ranges[index].FileNumber];
                offset = ranges[index].FileOffset + (position - ranges[index].DiskOffset);
            }

            uint latency = LatencyPart(read.LatencyUs, read.Length, consumed, length);
            WriteRow(writer, new PerReadDiskReadRow(completionUs, offset, requestNumber, read.DiskNumber, fileNumber, length, latency, flags),
                maxRows, ref writtenRows, ref truncatedRows);
            consumed += length;
            position = partEnd;
        }
    }

    private static int LastAtOrBefore(IReadOnlyList<IoReadLayoutRange> ranges, long offset)
    {
        int lo = 0;
        int hi = ranges.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (ranges[mid].DiskOffset <= offset)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo - 1;
    }

    private static uint LatencyPart(uint latencyUs, uint requestBytes, uint consumed, uint partBytes)
    {
        if (requestBytes == 0)
        {
            return latencyUs;
        }

        ulong start = (ulong)latencyUs * consumed / requestBytes;
        ulong end = (ulong)latencyUs * (consumed + partBytes) / requestBytes;
        return (uint)(end - start);
    }

    private static uint EncodeFlags(PerReadDiskRead read) =>
        (read.IrpFlags & IrpFlagsMask) | (read.Process switch
        {
            ReadProcessAttribution.GameTree => GameProcessFlag,
            ReadProcessAttribution.Other => OtherProcessFlag,
            _ => 0,
        });

    private static void WriteRow(BinaryWriter writer, PerReadDiskReadRow row, long maxRows, ref uint writtenRows, ref ulong truncatedRows)
    {
        if (writtenRows >= maxRows)
        {
            truncatedRows = truncatedRows == ulong.MaxValue ? truncatedRows : truncatedRows + 1;
            return;
        }

        writer.Write(row.CompletionUs);
        writer.Write(row.Offset);
        writer.Write(row.RequestNumber);
        writer.Write(row.DiskNumber);
        writer.Write(row.FileNumber);
        writer.Write(row.Length);
        writer.Write(row.LatencyUs);
        writer.Write(row.Flags);
        writtenRows++;
    }

    private static void WriteHeader(BinaryWriter writer, string sessionId, DateTimeOffset playStartedAtUtc, long observationStartedUs,
        long observationEndedUs, ulong missingReads, ulong truncatedRows, uint fileCount, uint recordCount)
    {
        writer.Write(Magic);
        writer.Write((uint)Version);
        writer.Write((uint)HeaderSize);
        writer.Write(Encoding.ASCII.GetBytes(sessionId));
        writer.Write(playStartedAtUtc.UtcDateTime.Ticks);
        writer.Write(observationStartedUs);
        writer.Write(observationEndedUs);
        writer.Write(missingReads);
        writer.Write(truncatedRows);
        writer.Write(fileCount);
        writer.Write(recordCount);
    }

    private static long RelativeUs(DateTimeOffset value, DateTimeOffset origin) =>
        (value.UtcDateTime.Ticks - origin.UtcDateTime.Ticks) / TimeSpan.TicksPerMicrosecond;

    private static long AddSaturated(long left, long right) => right > 0 && left > long.MaxValue - right ? long.MaxValue
        : right < 0 && left < long.MinValue - right ? long.MinValue
        : left + right;
}
