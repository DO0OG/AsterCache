using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AsterCache.Core.Trace;

public enum FileEventKind : byte
{
    Open = 1,
    Read = 2,
    Close = 3,
}

/// 플레이 전체의 파일 수준 이벤트 하나 (고정 48 바이트). Qpc 는 이벤트 시각의 QPC 틱 (Stopwatch 와 같은 시계)입니다.
/// 종류별 칸의 뜻:
/// - Open: Offset 은 이 파일 안에서만 쓰는 열기 번호 (닫기와 짝지을 키), Flags 는 열기 옵션 (CreateOptions 원값, 캐시 없는 열기 비트 0x8 포함), Status 는 공유 방식 (FileShare 원값), ExtraInfo 는 생성 방식 (CreateDisposition 원값).
/// - Read: Qpc 는 요청 시각, EndQpc 는 완료 시각 (완료 이벤트를 받지 못했으면 0), Offset 은 파일 안 위치, Size 는 요청 바이트, Flags 는 IoFlags 원값, Status 는 완료 상태 코드 (NtStatus, 완료가 없으면 0), ExtraInfo 는 완료 이벤트가 알린 처리 바이트의 하위 32 비트.
/// - Close: Offset 은 파일 객체 주소.
/// NameId 는 파일 이름 표의 번호 (1 부터, 0 은 이름을 모름). Process 는 ReadProcessAttribution 값 (1 은 게임 프로세스 트리, 2 는 그 밖).
[StructLayout(LayoutKind.Sequential, Pack = 1, Size = 48)]
public readonly record struct FileEventRecord(
    long Qpc,
    long EndQpc,
    long Offset,
    uint NameId,
    uint Size,
    uint Flags,
    uint Status,
    uint ExtraInfo,
    FileEventKind Kind,
    ReadProcessAttribution Process,
    ushort Reserved = 0);

/// 파일 수준 이벤트 기록을 저장하는 입력: 메모리 또는 임시 파일 목록과 파일 이름 표.
public sealed record FileEventLogData(
    string SessionId,
    PlayOrigin Origin,
    DateTimeOffset ObservedAtUtc,
    DateTimeOffset EndedAtUtc,
    IReadOnlyList<FileEventRecord> Records,
    IReadOnlyList<string> Names,
    ulong DroppedRecords,
    long? LimitReachedTick,
    long EventsLost,
    long? ObservationEndTick = null,
    long CompletionUnknownReads = 0);

/// 파일에서 읽은 기록 (시각은 플레이 시작 기준 마이크로초). 완료 시각이 없는 읽기의 EndUs 는 NoCompletion 입니다.
public readonly record struct FileEventRow(
    long Us, long EndUs, long Offset, uint NameId, uint Size, uint Flags, uint Status, uint ExtraInfo, FileEventKind Kind, ReadProcessAttribution Process, bool CompletionUnknown = false);

public sealed record FileEventLog(
    string SessionId,
    DateTimeOffset PlayStartedAtUtc,
    long ObservationStartedUs,
    long ObservationEndedUs,
    ulong DroppedRecords,
    long LimitReachedUs,
    long EventsLost,
    ulong ReadsWithoutCompletion,
    IReadOnlyList<string> Names,
    IReadOnlyList<FileEventRow> Records,
    uint CompletionUnknownReads = 0);

/// 플레이별 파일 수준 이벤트 (열기·읽기 요청과 완료·닫기) 를 이진 파일 `<플레이 파일 이름>.fileio.bin` 으로 저장하고 읽습니다.
/// 형식 (버전 1, 모든 수는 little endian):
/// - 머리 128 바이트: 0 `ACFILEV1`(8), 8 버전 u32, 12 머리 크기 u32 (128), 16 플레이 세션 ID ASCII 32 바이트, 48 플레이 시작 UTC 틱 i64, 56 관찰 시작 µs i64, 64 관찰 끝 µs i64 (모두 플레이 시작 기준),
///   72 기록 수 u64, 80 이름 수 u32, 84 완료 여부를 알 수 없는 읽기 수 u32, 88 이름 표 시작 위치 u64, 96 버린 기록 수 u64 (쓰기 지연·쓰기 실패·상한), 104 상한에 닿아 멈춘 시각 µs i64 (없으면 -1),
///   112 ETW 이벤트 유실 수 i64, 120 완료 이벤트를 받지 못한 읽기 수 u64.
/// - 기록 48 바이트씩: 시각 i64 µs (요청 또는 열기·닫기), 완료 시각 i64 µs (읽기만, 없으면 NoCompletion), 위치 i64 (읽기는 파일 안 위치, 열기·닫기는 이 파일 안에서만 쓰는 열기 번호), 이름 번호 u32, 크기 u32, 플래그 u32, 상태 u32, 추가 정보 u32, 종류 u8 (1 열기 2 읽기 3 닫기), 프로세스 u8 (1 게임 2 그 밖), 표시 u16 (1 이면 요청·완료 짝짓기 대기 표가 넘치거나 같은 IRP 가 겹쳐 완료 여부를 알 수 없는 읽기, 그 밖은 0).
///   종류별 칸의 뜻은 FileEventRecord 의 주석과 같습니다.
/// - 이름 표 (기록 뒤): 이름마다 u32 바이트 수 + UTF-8. 번호는 1 부터 표 순서입니다.
public static class FileEventLogStore
{
    public const string Suffix = ".fileio.bin";
    public const int Version = 1;
    public const int HeaderSize = 128;
    public const int RecordSize = 48;

    /// 완료 이벤트가 없는 읽기의 완료 시각 표시.
    public const long NoCompletion = long.MinValue;

    /// 파일 이벤트 기록 하나의 상한 (256 MiB): 임시 원본과 변환본 각각의 상한입니다.
    public const long MaxFileBytes = 256L * 1024 * 1024;

    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ACFILEV1");
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static string StagePath(string directory, string sessionId) => Path.Combine(directory, $".{sessionId}.fileio.tmp");

    /// 임시 이름으로 쓴 뒤 path 로 바꿔 끼웁니다 (바꿔 끼우기는 호출자가 게시 단계에서 합니다). 상한을 넘는 기록은 쓰지 않고 머리의 버린 수에 더합니다.
    public static void Write(string path, FileEventLogData data, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!Guid.TryParseExact(data.SessionId, "N", out _))
        {
            throw new ArgumentException("A play session ID must be a 32-character GUID.", nameof(data));
        }

        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        long nameBytes = data.Names.Sum(n => 4L + Utf8.GetByteCount(n));
        long maxRecords = Math.Max(0, (MaxFileBytes - HeaderSize - nameBytes) / RecordSize);
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 256 * 1024, FileOptions.SequentialScan))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
            {
                writer.Write(new byte[HeaderSize]); // 머리는 기록을 다 쓴 뒤 채움
                ulong written = 0;
                ulong noCompletion = 0;
                ulong afterEnd = 0;
                long originTick = data.Origin.StartedTick;
                for (int i = 0; i < data.Records.Count && written < (ulong)maxRecords; i++)
                {
                    if ((i & 0xFFFF) == 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                    }

                    FileEventRecord r = data.Records[i];
                    if (data.ObservationEndTick is { } end && r.Qpc > end)
                    {
                        afterEnd++;
                        continue; // 관찰이 끝난 시각 뒤의 이벤트는 목록 중간에 섞여 있어도 저장하지 않음
                    }

                    if (r.Kind == FileEventKind.Read && data.ObservationEndTick is { } readEnd && r.EndQpc > readEnd)
                    {
                        r = r with { EndQpc = 0, Status = 0, ExtraInfo = 0 }; // 종료 뒤에 완료된 읽기는 요청만 남기고 완료는 저장하지 않음
                    }

                    bool read = r.Kind == FileEventKind.Read;
                    if (read && r.EndQpc == 0 && r.Reserved == 0)
                    {
                        noCompletion++; // 완료 여부를 알 수 없는 읽기 (Reserved 1) 는 따로 세므로 뺌
                    }

                    writer.Write(RelativeUs(r.Qpc, originTick));
                    writer.Write(read && r.EndQpc != 0 ? RelativeUs(r.EndQpc, originTick) : NoCompletion);
                    writer.Write(r.Offset);
                    writer.Write(r.NameId);
                    writer.Write(r.Size);
                    writer.Write(r.Flags);
                    writer.Write(r.Status);
                    writer.Write(r.ExtraInfo);
                    writer.Write((byte)r.Kind);
                    writer.Write((byte)r.Process);
                    writer.Write(r.Reserved);
                    written++;
                }

                long namesAt = stream.Position;
                foreach (string name in data.Names)
                {
                    byte[] bytes = Utf8.GetBytes(name);
                    writer.Write((uint)bytes.Length);
                    writer.Write(bytes);
                }

                ulong dropped = data.DroppedRecords + (ulong)Math.Max(0, data.Records.Count - (long)written - (long)afterEnd); // 종료 뒤의 기록은 누락이 아님
                stream.Position = 0;
                writer.Write(Magic);
                writer.Write((uint)Version);
                writer.Write((uint)HeaderSize);
                writer.Write(Encoding.ASCII.GetBytes(data.SessionId));
                writer.Write(data.Origin.StartedAtUtc.UtcDateTime.Ticks);
                writer.Write(RelativeUs(data.ObservedAtUtc, data.Origin.StartedAtUtc));
                writer.Write(RelativeUs(data.EndedAtUtc, data.Origin.StartedAtUtc));
                writer.Write(written);
                writer.Write((uint)data.Names.Count);
                writer.Write((uint)Math.Min(uint.MaxValue, Math.Max(0, data.CompletionUnknownReads)));
                writer.Write((ulong)namesAt);
                writer.Write(dropped);
                writer.Write(data.LimitReachedTick is { } limit ? RelativeUs(limit, originTick) : -1L);
                writer.Write(Math.Max(0, data.EventsLost));
                writer.Write(noCompletion);
                cancellationToken.ThrowIfCancellationRequested();
                stream.Flush(flushToDisk: true);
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
                // 지우지 못한 임시 파일은 다음 정리에서 제거합니다.
            }

            throw;
        }
    }

    public static FileEventLog Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024, FileOptions.SequentialScan);
        if (stream.Length < HeaderSize)
        {
            throw new InvalidDataException("The file event log is too short.");
        }

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (!reader.ReadBytes(Magic.Length).SequenceEqual(Magic) || reader.ReadUInt32() != Version || reader.ReadUInt32() != HeaderSize)
        {
            throw new InvalidDataException("The file event log header is not supported.");
        }

        string sessionId = Encoding.ASCII.GetString(reader.ReadBytes(32));
        long startedTicks = reader.ReadInt64();
        long observationStartedUs = reader.ReadInt64();
        long observationEndedUs = reader.ReadInt64();
        ulong recordCount = reader.ReadUInt64();
        uint nameCount = reader.ReadUInt32();
        uint completionUnknown = reader.ReadUInt32();
        ulong namesAt = reader.ReadUInt64();
        ulong dropped = reader.ReadUInt64();
        long limitUs = reader.ReadInt64();
        long eventsLost = reader.ReadInt64();
        ulong noCompletion = reader.ReadUInt64();
        if (recordCount > (ulong)(stream.Length - HeaderSize) / RecordSize || namesAt != HeaderSize + (recordCount * RecordSize) || namesAt > (ulong)stream.Length
            || startedTicks < DateTime.MinValue.Ticks || startedTicks > DateTime.MaxValue.Ticks)
        {
            throw new InvalidDataException("The file event log counts are invalid.");
        }

        var rows = new List<FileEventRow>((int)recordCount);
        for (ulong i = 0; i < recordCount; i++)
        {
            long us = reader.ReadInt64();
            long endUs = reader.ReadInt64();
            long offset = reader.ReadInt64();
            uint nameId = reader.ReadUInt32();
            uint size = reader.ReadUInt32();
            uint flags = reader.ReadUInt32();
            uint status = reader.ReadUInt32();
            uint extra = reader.ReadUInt32();
            var kind = (FileEventKind)reader.ReadByte();
            var process = (ReadProcessAttribution)reader.ReadByte();
            ushort reserved = reader.ReadUInt16();
            rows.Add(new FileEventRow(us, endUs, offset, nameId, size, flags, status, extra, kind, process, reserved == 1));
        }

        var names = new List<string>((int)nameCount);
        for (uint i = 0; i < nameCount; i++)
        {
            uint length = reader.ReadUInt32();
            if (length > stream.Length - stream.Position)
            {
                throw new InvalidDataException("The file event log name table is truncated.");
            }

            names.Add(Utf8.GetString(reader.ReadBytes((int)length)));
        }

        return new FileEventLog(sessionId, new DateTimeOffset(startedTicks, TimeSpan.Zero), observationStartedUs, observationEndedUs, dropped, limitUs, eventsLost, noCompletion, names, rows, completionUnknown);
    }

    private static long RelativeUs(DateTimeOffset value, DateTimeOffset origin) => (value.UtcDateTime.Ticks - origin.UtcDateTime.Ticks) / TimeSpan.TicksPerMicrosecond;

    private static long RelativeUs(long timestamp, long originTick) => (long)((Int128)(timestamp - originTick) * 1_000_000 / Stopwatch.Frequency);
}

/// 수집이 끝난 파일 수준 이벤트 (Release 는 임시 파일을 지움).
public sealed class FileEventSnapshot(
    SpooledRecords<FileEventRecord> records, IReadOnlyList<string> names, ulong droppedRecords, long? limitReachedTick, long readsWithoutCompletion, long? observationEndTick = null,
    long completionUnknownReads = 0) : IDisposable
{
    public SpooledRecords<FileEventRecord> Records { get; } = records;

    public IReadOnlyList<string> Names { get; } = names;

    /// 쓰기 지연 또는 상한 때문에 버린 기록 수.
    public ulong DroppedRecords { get; } = droppedRecords;

    public long? LimitReachedTick { get; } = limitReachedTick;

    /// 완료 이벤트를 받지 못한 읽기 수 ("파일 수준 읽기 완료 이벤트가 오지 않는 읽기" 의 실측).
    public long ReadsWithoutCompletion { get; } = readsWithoutCompletion;

    /// 관찰이 끝난 시각 (QPC 틱), 없으면 null: 이 시각 뒤의 이벤트는 저장하지 않습니다.
    public long? ObservationEndTick { get; } = observationEndTick;

    /// 요청과 완료를 짝짓는 대기 표가 넘치거나 같은 IRP 가 겹쳐 완료 여부를 알 수 없게 된 읽기 수 (완료가 오지 않은 읽기와 구분).
    public long CompletionUnknownReads { get; } = completionUnknownReads;

    public void Dispose() => Records.Dispose();
}
