using System.Diagnostics;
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

/// 완료 시각은 이벤트의 QPC 틱 (Stopwatch 와 같은 시계) 입니다. 배열에 미리 담기므로 참조 필드는 두지 않습니다.
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 40)]
public readonly record struct PerReadDiskRead(
    long CompletionTimestamp,
    long DiskOffset,
    uint DiskNumber,
    uint Length,
    uint LatencyUs,
    uint IrpFlags,
    ReadProcessAttribution Process);

/// 플레이 기록 (PlayRecorder) 의 그 플레이 세션 시작: 읽기별 기록의 시각 원점입니다 (play_series 의 t_s 와 같은 원점).
public readonly record struct PlayOrigin(DateTimeOffset StartedAtUtc, long StartedTick);

/// 추적 세션이 끝난 뒤의 개별 디스크 읽기 완료입니다. Lease 는 이 읽기들이 점유한 서비스 전체 버퍼 예산이고, 더 쓰지 않게 되면 Release 로 돌려줍니다.
public sealed record PerReadDiskReadSnapshot(
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset EndedAtUtc,
    IReadOnlyList<PerReadDiskRead> Reads,
    long DroppedReads,
    PerReadBufferLease? Lease = null,
    long? LimitReachedTick = null,
    long? ObservationEndTick = null)
{
    /// 디스크에 흘려 쓴 읽기 목록의 임시 파일은 같이 지우고, 서비스 전체 버퍼 예산을 돌려줍니다.
    public void Release()
    {
        (Reads as IDisposable)?.Dispose();
        Lease?.Release();
    }
}

public readonly record struct PerReadDiskReadRow(
    long CompletionUs,
    long Offset,
    uint RequestNumber,
    uint DiskNumber,
    uint FileNumber,
    uint Length,
    uint LatencyUs,
    uint Flags);

/// 파일 하나의 세대: 읽을 때의 파일 ID·크기·수정 시각·ChangeTime (UTC 틱) 이고, 모르는 값은 0·-1·-1·-1 입니다.
public readonly record struct PerReadFileGeneration(ulong FileReference, long Size, long MTimeTicks, long ChangeTimeTicks = -1);

/// 학습에 쓰는 플레이 메타데이터의 끝 부분: 그 플레이의 ETW 유실 수와 파일 표 (Files) 와 같은 순서의 파일 세대.
/// LimitReachedUs 는 읽기 기록이 디스크 상한에 닿아 멈춘 시각 (플레이 시작 뒤 마이크로초, 버전 4 부터 저장, 닿지 않았거나 모르면 -1).
public sealed record PerReadLearningMeta(long EventsLost, IReadOnlyList<PerReadFileGeneration> Files, long LimitReachedUs = -1);

/// Learning 이 없는 버전 1 은 진단에만 쓰고 학습에는 쓰지 않습니다.
public sealed record PerReadDiskReadLog(
    string SessionId,
    DateTimeOffset PlayStartedAtUtc,
    long ObservationStartedUs,
    long ObservationEndedUs,
    ulong MissingReads,
    ulong TruncatedRecords,
    IReadOnlyList<string> Files,
    IReadOnlyList<PerReadDiskReadRow> Records,
    PerReadLearningMeta? Learning = null);

/// 플레이별 물리 디스크 읽기 완료를 이진 파일로 저장하고 읽습니다.
public static class PerReadDiskReadLogStore
{
    public const int Version = 1;

    /// 버전 2 는 파일별 ChangeTime 이 없고 버전 3 부터 이를 저장합니다. 버전 4 는 학습 메타데이터 머리에 기록이 상한에 닿아 멈춘 시각 (LimitReachedUs, 8 바이트) 을 더합니다.
    public const int PreviousLearningVersion = 2;
    public const int ChangeTimeLearningVersion = 3;
    public const int LearningVersion = 4;
    public const int HeaderSize = 96;
    public const int RecordSize = 40;

    /// 플레이 하나의 읽기별 기록 상한 (256 MiB, 한 플레이의 게임 디스크 읽기 약 350만 건이 약 140 MiB): 임시 원본과 변환본 각각의 상한입니다. 넘으면 그 시각을 남기고 멈춥니다.
    public const int MaxFileBytes = 256 * 1024 * 1024;

    /// 한 게임의 읽기별 기록 파일을 이 합계 아래로 유지합니다 (최신 한 개는 항상 남김).
    public const long RetainedTotalBytes = 2L * 1024 * 1024 * 1024;

    /// 서비스가 학습용으로 메모리에 읽어 들이는 기록의 행 수 상한 (행 하나 40 바이트, 상한 80 MB). 이보다 큰 기록은 학습에서 뺍니다.
    public const int LearningMaxRecords = 2_000_000;
    public const int MaxBufferedBytes = 16 * 1024 * 1024;
    public const int MaxBufferedReads = MaxBufferedBytes / RecordSize;
    public const int RetainedRunFiles = 8;
    public const uint IrpFlagsMask = 0x1fff_ffff;

    /// 서비스 자신의 읽기와 겹친 행 표시 (IRP 표시는 하위 16 비트만 쓰여 이 비트는 비어 있음). 쓸 때 서비스의 읽기 기록과 맞춰 켭니다.
    public const uint ServiceReadFlag = 0x2000_0000;
    public const uint GameProcessFlag = 0x4000_0000;
    public const uint OtherProcessFlag = 0x8000_0000;

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ACRREAD1");
    private static readonly byte[] LearningMagic = Encoding.ASCII.GetBytes("ACRLEARN");
    private const int PreviousLearningFixedBytes = 20;
    private const int LearningFixedBytes = 28;
    private const int PreviousLearningFileBytes = 24;
    private const int LearningFileBytes = 32;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private const string Suffix = ".reads.bin";

    public static string StagePath(string directory, string sessionId) => Path.Combine(directory, $".{sessionId}.reads.tmp");

    public static string RunPath(string runPath) => runPath + Suffix;

    /// 임시 파일에 쓴 뒤 바꿔 끼웁니다. mayPublish 는 바꿔 끼우기 직전에 다시 확인하고, 거짓이면 임시 파일을 지우고 게시하지 않습니다 (false 반환).
    public static bool WriteForRun(string runPath, PerReadDiskReadSnapshot snapshot, string sessionId, PlayOrigin origin,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, Func<bool>? mayPublish = null) =>
        WriteForRun(runPath, snapshot, sessionId, origin, allowedRoots, layout, mayPublish, MaxFileBytes, default, null);

    internal static bool WriteForRun(string runPath, PerReadDiskReadSnapshot snapshot, string sessionId, PlayOrigin origin,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, Func<bool>? mayPublish, int maxFileBytes, long? eventsLost = null) =>
        WriteForRun(runPath, snapshot, sessionId, origin, allowedRoots, layout, mayPublish, maxFileBytes, default, null, eventsLost is { } lost ? new LearningInput(lost, null) : null);

    /// Diagnostic files are prepared under a play-specific temporary name. The caller publishes all three artifacts together.
    public static bool StageForPlay(string path, PerReadDiskReadSnapshot snapshot, string sessionId, PlayOrigin origin,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, CancellationToken cancellationToken) =>
        WriteForRun(path, snapshot, sessionId, origin, allowedRoots, layout, null, MaxFileBytes, cancellationToken, path);

    /// 학습용 메타데이터를 붙여 (버전 2) 플레이 진단 파일을 준비합니다. eventsLost 는 그 플레이의 ETW 유실 수이고,
    /// isServiceRead (경로, 파일 오프셋, 길이, 완료 시각 µs → 서비스 자신의 읽기와 겹침) 가 참인 행에는 ServiceReadFlag 를 켭니다.
    public static bool StageForPlay(string path, PerReadDiskReadSnapshot snapshot, string sessionId, PlayOrigin origin,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, long eventsLost, Func<string, long, long, long, bool>? isServiceRead, CancellationToken cancellationToken) =>
        WriteForRun(path, snapshot, sessionId, origin, allowedRoots, layout, null, MaxFileBytes, cancellationToken, path, new LearningInput(eventsLost, isServiceRead));

    private sealed record LearningInput(long EventsLost, Func<string, long, long, long, bool>? IsServiceRead);

    private static bool WriteForRun(string runPath, PerReadDiskReadSnapshot snapshot, string sessionId, PlayOrigin origin,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, Func<bool>? mayPublish, int maxFileBytes, CancellationToken cancellationToken, string? stagedPath,
        LearningInput? learning = null)
    {
        DateTimeOffset playStartedAtUtc = origin.StartedAtUtc;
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

        string path = stagedPath ?? RunPath(runPath);
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        long tableBytes = HeaderSize;
        int[] fileNumbers = layout is null ? [] : FileNumbers(layout, allowedRoots, maxFileBytes, cancellationToken, out tableBytes,
            learning is null ? 0 : LearningFixedBytes, learning is null ? 0 : LearningFileBytes);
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
                int version = learning is null ? Version : LearningVersion;
                WriteHeader(writer, version, sessionGuid.ToString("N"), playStartedAtUtc, RelativeUs(snapshot.ObservedAtUtc, playStartedAtUtc),
                    RelativeUs(snapshot.EndedAtUtc, playStartedAtUtc), (ulong)Math.Max(0, snapshot.DroppedReads), 0, (uint)fileCount, 0);
                if (layout is not null)
                {
                    for (int i = 0; i < fileNumbers.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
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

                long learningBytes = learning is null ? 0 : LearningFixedBytes + ((long)fileCount * LearningFileBytes);
                long maxRows = Math.Max(0, (maxFileBytes - stream.Position - learningBytes) / RecordSize);
                uint writtenRows = 0;
                ulong truncatedRows = 0;
                Dictionary<uint, IoReadLayoutRange[]> rangesByDisk = RangesByDisk(layout, cancellationToken);
                var rows = new List<PerReadDiskReadRow>();
                uint requestNumber = 0;
                for (int i = 0; i < snapshot.Reads.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    requestNumber++;
                    PerReadDiskRead read = snapshot.Reads[i];
                    if (snapshot.ObservationEndTick is { } observationEnd && read.CompletionTimestamp > observationEnd)
                    {
                        continue; // 관찰이 끝난 시각 뒤에 완료된 읽기는 목록 중간에 섞여 있어도 저장하지 않음
                    }

                    rows.Clear();
                    RowsOf(rows, read, requestNumber, RelativeUs(read.CompletionTimestamp, origin.StartedTick), rangesByDisk, fileNumbers, cancellationToken, layout, learning?.IsServiceRead);
                    if (writtenRows + (long)rows.Count > maxRows)
                    {
                        // 한 요청의 일부 행만 남지 않게 요청 단위로 적고, 못 들어간 행은 헤더의 잘린 수에 더함
                        truncatedRows += (ulong)rows.Count;
                        continue;
                    }

                    foreach (PerReadDiskReadRow row in rows)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        WriteRow(writer, row);
                        writtenRows++;
                    }
                }

                if (learning is not null)
                {
                    long limitUs = snapshot.LimitReachedTick is { } limitTick ? RelativeUs(limitTick, origin.StartedTick) : -1;
                    WriteLearning(writer, learning.EventsLost, limitUs, layout?.Files, fileNumbers, (uint)fileCount);
                }

                stream.Position = 0;
                WriteHeader(writer, version, sessionGuid.ToString("N"), playStartedAtUtc, RelativeUs(snapshot.ObservedAtUtc, playStartedAtUtc),
                    RelativeUs(snapshot.EndedAtUtc, playStartedAtUtc), (ulong)Math.Max(0, snapshot.DroppedReads), truncatedRows, (uint)fileCount, writtenRows);
                cancellationToken.ThrowIfCancellationRequested();
                stream.Flush(flushToDisk: true);
                cancellationToken.ThrowIfCancellationRequested();
                if (stream.Length > maxFileBytes || stream.Length != tableBytes + ((long)writtenRows * RecordSize) + learningBytes)
                {
                    throw new InvalidDataException("The per-read log exceeded its size limit.");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (stagedPath is not null)
            {
                File.Move(temp, stagedPath, overwrite: true);
                return true;
            }

            if (mayPublish is not null && !mayPublish())
            {
                File.Delete(temp);
                return false;
            }

            File.Move(temp, path, overwrite: true);
            return true;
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

    public static PerReadDiskReadLog Read(string path, int maxRecords = int.MaxValue, Func<bool>? cancelled = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        if (stream.Length < HeaderSize || stream.Length > MaxFileBytes)
        {
            throw new InvalidDataException("The per-read log size is invalid.");
        }

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        bool magicOk = reader.ReadBytes(Magic.Length).SequenceEqual(Magic);
        uint version = reader.ReadUInt32();
        if (!magicOk || (version != Version && version is < PreviousLearningVersion or > LearningVersion) || reader.ReadUInt32() != HeaderSize)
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

        if (recordCount > maxRecords)
        {
            throw new InvalidDataException("The per-read log has more rows than the caller reads into memory.");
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

        long learningBytes = version >= PreviousLearningVersion
            ? (version >= LearningVersion ? LearningFixedBytes : PreviousLearningFixedBytes) + ((long)fileCount * (version == PreviousLearningVersion ? PreviousLearningFileBytes : LearningFileBytes))
            : 0;
        long expectedLength = stream.Position + ((long)recordCount * RecordSize) + learningBytes;
        if (expectedLength != stream.Length)
        {
            throw new InvalidDataException("The per-read log record table is truncated or has trailing data.");
        }

        var records = new List<PerReadDiskReadRow>((int)recordCount);
        for (uint i = 0; i < recordCount; i++)
        {
            if ((i & 0xFFFF) == 0 && cancelled?.Invoke() == true)
            {
                throw new OperationCanceledException(); // 등록 게임이 시작되면 행을 다 읽기 전에 멈춤
            }

            var row = new PerReadDiskReadRow(reader.ReadInt64(), reader.ReadInt64(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(),
                reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32());
            if (row.FileNumber > fileCount)
            {
                throw new InvalidDataException("A per-read record references an unknown file.");
            }

            records.Add(row);
        }

        PerReadLearningMeta? learning = null;
        if (version >= PreviousLearningVersion)
        {
            if (!reader.ReadBytes(LearningMagic.Length).SequenceEqual(LearningMagic))
            {
                throw new InvalidDataException("The per-read log learning metadata is invalid.");
            }

            long eventsLost = reader.ReadInt64();
            if (eventsLost < 0 || reader.ReadUInt32() != fileCount)
            {
                throw new InvalidDataException("The per-read log learning metadata is inconsistent.");
            }

            long limitReachedUs = version >= LearningVersion ? reader.ReadInt64() : -1;
            var generations = new List<PerReadFileGeneration>((int)fileCount);
            for (uint i = 0; i < fileCount; i++)
            {
                ulong reference = reader.ReadUInt64();
                long size = reader.ReadInt64();
                long mtime = reader.ReadInt64();
                long changeTime = version >= ChangeTimeLearningVersion ? reader.ReadInt64() : -1;
                generations.Add(new PerReadFileGeneration(reference, size, mtime, changeTime));
            }

            learning = new PerReadLearningMeta(eventsLost, generations, limitReachedUs);
        }

        return new PerReadDiskReadLog(sessionGuid.ToString("N"), new DateTimeOffset(playStartedTicks, TimeSpan.Zero), observationStartedUs,
            observationEndedUs, missingReads, truncatedRecords, files, records, learning);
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

    /// 같은 플레이 파일 이름을 쓰는 읽기별 진단 파일 가운데 게임별 최근 8개만 남깁니다.
    public static void KeepRecentPlayFiles(string directory, string gameKey)
    {
        var pattern = new System.Text.RegularExpressions.Regex($@"^{System.Text.RegularExpressions.Regex.Escape(gameKey)}_(\d{{8}}-\d{{6}}){System.Text.RegularExpressions.Regex.Escape(Suffix)}$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        List<(string Path, string Stamp)> files = [];
        foreach (string path in Directory.EnumerateFiles(directory, gameKey + "_*" + Suffix))
        {
            System.Text.RegularExpressions.Match match = pattern.Match(Path.GetFileName(path));
            if (match.Success)
            {
                files.Add((path, match.Groups[1].Value));
            }
        }

        long keptBytes = 0;
        int kept = 0;
        foreach ((string path, _) in files.OrderByDescending(file => file.Stamp, StringComparer.Ordinal))
        {
            try
            {
                long length = new FileInfo(path).Length;
                keptBytes += length;
                if (kept++ >= RetainedRunFiles || (kept > 1 && keptBytes > RetainedTotalBytes)) // 개수와 합계 두 상한: 가장 최신 파일은 크기와 무관하게 남김
                {
                    File.Delete(path);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 지우지 못한 옛 파일은 다음 플레이에서 다시 지웁니다.
            }
        }
    }

    public static ReadProcessAttribution ProcessOf(uint flags) => ((flags >> 30) & 0x3) switch
    {
        1 => ReadProcessAttribution.GameTree,
        2 => ReadProcessAttribution.Other,
        _ => ReadProcessAttribution.Unknown,
    };

    public static uint IrpFlagsOf(uint flags) => flags & IrpFlagsMask;

    private static int[] FileNumbers(IoReadLayout layout, IReadOnlyCollection<string> roots, int maxFileBytes, CancellationToken cancellationToken, out long tableBytes,
        long reserveFixedBytes = 0, long reserveBytesPerFile = 0)
    {
        var fileNumbers = new int[layout.Files.Count];
        string[] normalizedRoots = roots.Select(FullPathOrNull).Where(root => root is not null).Select(root => root!).ToArray();
        tableBytes = HeaderSize;
        int nextNumber = 1;
        for (int i = 0; i < layout.Files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            if (nextBytes + reserveFixedBytes + (nextNumber * reserveBytesPerFile) + RecordSize > maxFileBytes)
            {
                break; // 뒤에 붙는 학습용 메타데이터 자리도 남겨 둠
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

    private static Dictionary<uint, IoReadLayoutRange[]> RangesByDisk(IoReadLayout? layout, CancellationToken cancellationToken)
    {
        if (layout is null)
        {
            return [];
        }

        var byDisk = new Dictionary<uint, List<IoReadLayoutRange>>();
        foreach (IoReadLayoutRange range in layout.Ranges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (range.Length <= 0 || range.DiskOffset < 0 || range.DiskOffset > long.MaxValue - range.Length
                || range.FileOffset < 0 || range.FileOffset > long.MaxValue - range.Length)
            {
                continue;
            }

            if (!byDisk.TryGetValue(range.DiskNumber, out List<IoReadLayoutRange>? ranges))
            {
                byDisk.Add(range.DiskNumber, ranges = []);
            }

            ranges.Add(range);
        }

        var result = new Dictionary<uint, IoReadLayoutRange[]>(byDisk.Count);
        foreach ((uint disk, List<IoReadLayoutRange> ranges) in byDisk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ranges.Sort((left, right) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return left.DiskOffset.CompareTo(right.DiskOffset);
            });
            result.Add(disk, [.. ranges]);
        }

        return result;
    }

    // 요청 하나를 파일 구간별 행으로 나눠 rows 에 더합니다 (나뉜 행은 같은 요청 순번, 길이·지연의 합은 보존).
    private static void RowsOf(List<PerReadDiskReadRow> rows, PerReadDiskRead read, uint requestNumber, long completionUs,
        IReadOnlyDictionary<uint, IoReadLayoutRange[]> rangesByDisk, IReadOnlyList<int> fileNumbers, CancellationToken cancellationToken,
        IoReadLayout? layout = null, Func<string, long, long, long, bool>? isServiceRead = null)
    {
        uint flags = EncodeFlags(read);
        if (read.Length == 0 || read.DiskOffset < 0 || read.DiskOffset > long.MaxValue - read.Length
            || !rangesByDisk.TryGetValue(read.DiskNumber, out IoReadLayoutRange[]? ranges))
        {
            rows.Add(new PerReadDiskReadRow(completionUs, read.DiskOffset, requestNumber, read.DiskNumber, 0, read.Length, read.LatencyUs, flags));
            return;
        }

        long position = read.DiskOffset;
        long end = read.DiskOffset + read.Length;
        uint consumed = 0;
        while (position < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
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
            uint rowFlags = flags;
            if (inRange && ranges[index].FileNumber >= 0 && ranges[index].FileNumber < fileNumbers.Count
                && fileNumbers[ranges[index].FileNumber] > 0)
            {
                fileNumber = (uint)fileNumbers[ranges[index].FileNumber];
                offset = ranges[index].FileOffset + (position - ranges[index].DiskOffset);
                if (isServiceRead is not null && layout is not null && isServiceRead(layout.Files[ranges[index].FileNumber].Path, offset, length, completionUs))
                {
                    rowFlags |= ServiceReadFlag;
                }
            }

            uint latency = LatencyPart(read.LatencyUs, read.Length, consumed, length);
            rows.Add(new PerReadDiskReadRow(completionUs, offset, requestNumber, read.DiskNumber, fileNumber, length, latency, rowFlags));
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

    private static void WriteRow(BinaryWriter writer, PerReadDiskReadRow row)
    {
        writer.Write(row.CompletionUs);
        writer.Write(row.Offset);
        writer.Write(row.RequestNumber);
        writer.Write(row.DiskNumber);
        writer.Write(row.FileNumber);
        writer.Write(row.Length);
        writer.Write(row.LatencyUs);
        writer.Write(row.Flags);
    }

    // 파일 표 (번호가 붙은 파일, 표와 같은 순서) 의 세대와 ETW 유실 수를 기록 끝에 적습니다.
    private static void WriteLearning(BinaryWriter writer, long eventsLost, long limitReachedUs, IReadOnlyList<IoSummaryFile>? files, int[] fileNumbers, uint fileCount)
    {
        writer.Write(LearningMagic);
        writer.Write(Math.Max(0, eventsLost));
        writer.Write(fileCount);
        writer.Write(limitReachedUs);
        for (int i = 0; i < fileNumbers.Length; i++)
        {
            if (fileNumbers[i] == 0 || files is null)
            {
                continue;
            }

            if (files[i].ChangedDuringSession)
            {
                writer.Write(0UL);
                writer.Write(-1L);
                writer.Write(-1L);
                writer.Write(-1L);
            }
            else
            {
                writer.Write(files[i].FileReference);
                writer.Write(files[i].Size);
                writer.Write(files[i].MTimeTicks);
                writer.Write(files[i].ChangeTimeTicks);
            }
        }
    }

    private static void WriteHeader(BinaryWriter writer, int version, string sessionId, DateTimeOffset playStartedAtUtc, long observationStartedUs,
        long observationEndedUs, ulong missingReads, ulong truncatedRows, uint fileCount, uint recordCount)
    {
        writer.Write(Magic);
        writer.Write((uint)version);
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

    // 플레이 세션 시작 틱을 원점으로 한 부호 있는 마이크로초 (원점보다 앞선 완료는 음수).
    private static long RelativeUs(long timestamp, long originTick) =>
        (long)((Int128)(timestamp - originTick) * 1_000_000 / Stopwatch.Frequency);
}
