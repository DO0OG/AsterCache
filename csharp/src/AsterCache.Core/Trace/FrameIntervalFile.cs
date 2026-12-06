using System.Diagnostics;
using System.Text;

namespace AsterCache.Core.Trace;

/// 읽은 프레임 간격 기록 (시각은 플레이 시작 기준 마이크로초).
public readonly record struct FrameIntervalRow(long EndUs, uint DeltaUs);

public sealed record FrameIntervalLog(string SessionId, DateTimeOffset PlayStartedAtUtc, bool Capped, IReadOnlyList<FrameIntervalRow> Rows);

/// 플레이 전체의 프레임 간격을 프레임마다 한 줄씩 남기는 이진 파일 `<플레이 파일 이름>.frames.bin` 의 쓰기 쪽입니다.
/// 형식 (버전 1, little endian):
/// - 머리 64 바이트: 0 `ACFRAME1`(8), 8 버전 u32, 12 머리 크기 u32 (64), 16 플레이 세션 ID ASCII 32 바이트, 48 플레이 시작 UTC 틱 i64, 56 간격 수 u64 (정상 종료 때 채움, 0 이면 파일 길이로 셈).
/// - 기록 12 바이트씩: 프레임 (Present 시작) 의 시각 i64 µs (플레이 시작 기준), 앞 프레임과의 간격 u32 µs (4,294 초 넘으면 최댓값).
/// 첫 프레임은 앞 프레임이 없어 기록이 없고, 1 초 이상 간격 (멈춤) 도 그대로 남깁니다.
/// 파일 상한 (MaxBytes) 에 닿으면 그 뒤 프레임은 담지 않고 Capped 를 남깁니다: 머리의 예약 칸에 상한 표시 (간격 수의 최상위 비트) 를 씁니다.
/// 프레임 세션의 표본 루프 스레드 하나에서만 부르고, 쓰기는 모아서 (64 KiB) 합니다.
public sealed class FrameIntervalFileWriter : IDisposable
{
    public const int HeaderSize = 64;
    public const int RecordSize = 12;
    public const long MaxBytes = 64L * 1024 * 1024;
    private const ulong CappedBit = 1UL << 63;

    private readonly FileStream _stream;
    private readonly BinaryWriter _writer;
    private readonly long _originTick;
    private ulong _count;
    private bool _capped;
    private bool _disposed;

    public FrameIntervalFileWriter(string path, string sessionId, DateTimeOffset startedAtUtc, long originTick)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _originTick = originTick;
        _stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 64 * 1024);
        _writer = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);
        WriteHeader(sessionId, startedAtUtc);
    }

    public bool Capped => _capped;

    /// 간격 하나를 더합니다 (endTick: 프레임의 QPC 틱, deltaTicks: 앞 프레임과의 간격 틱).
    public void Add(long endTick, long deltaTicks)
    {
        if (_disposed || _capped)
        {
            return;
        }

        if (HeaderSize + ((long)(_count + 1) * RecordSize) > MaxBytes)
        {
            _capped = true;
            return;
        }

        _writer.Write((long)((Int128)(endTick - _originTick) * 1_000_000 / Stopwatch.Frequency));
        Int128 deltaUs = (Int128)Math.Max(0, deltaTicks) * 1_000_000 / Stopwatch.Frequency;
        _writer.Write(deltaUs > uint.MaxValue ? uint.MaxValue : (uint)deltaUs);
        _count++;
    }

    private void WriteHeader(string sessionId, DateTimeOffset startedAtUtc)
    {
        _stream.Position = 0;
        _writer.Write(FrameIntervalFile.Magic);
        _writer.Write(1u);
        _writer.Write((uint)HeaderSize);
        _writer.Write(Encoding.ASCII.GetBytes(sessionId.PadRight(32, '0')[..32]));
        _writer.Write(startedAtUtc.UtcDateTime.Ticks);
        _writer.Write(0UL);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _writer.Flush();
        _stream.Position = HeaderSize - sizeof(ulong);
        _writer.Write(_count | (_capped ? CappedBit : 0));
        _writer.Flush();
        _writer.Dispose();
        _stream.Dispose();
    }
}

public static class FrameIntervalFile
{
    public const string Suffix = ".frames.bin";
    internal static readonly byte[] Magic = Encoding.ASCII.GetBytes("ACFRAME1");

    public static FrameIntervalLog Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (stream.Length < FrameIntervalFileWriter.HeaderSize || !reader.ReadBytes(Magic.Length).SequenceEqual(Magic) || reader.ReadUInt32() != 1 || reader.ReadUInt32() != FrameIntervalFileWriter.HeaderSize)
        {
            throw new InvalidDataException("The frame interval log header is not supported.");
        }

        string sessionId = Encoding.ASCII.GetString(reader.ReadBytes(32));
        long startedTicks = reader.ReadInt64();
        ulong stored = reader.ReadUInt64();
        bool capped = (stored & (1UL << 63)) != 0;
        long available = (stream.Length - FrameIntervalFileWriter.HeaderSize) / FrameIntervalFileWriter.RecordSize;
        long count = (stored & ~(1UL << 63)) is var n and > 0 ? Math.Min((long)n, available) : available; // 비정상 종료로 간격 수가 0 이면 파일 길이로 셈
        if (startedTicks < DateTime.MinValue.Ticks || startedTicks > DateTime.MaxValue.Ticks)
        {
            throw new InvalidDataException("The frame interval log start time is invalid.");
        }

        var rows = new List<FrameIntervalRow>((int)Math.Min(count, int.MaxValue));
        for (long i = 0; i < count; i++)
        {
            rows.Add(new FrameIntervalRow(reader.ReadInt64(), reader.ReadUInt32()));
        }

        return new FrameIntervalLog(sessionId, new DateTimeOffset(startedTicks, TimeSpan.Zero), capped, rows);
    }
}
