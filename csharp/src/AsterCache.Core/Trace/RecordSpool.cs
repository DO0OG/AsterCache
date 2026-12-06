using System.Collections;
using System.Runtime.InteropServices;

namespace AsterCache.Core.Trace;

/// 고정 크기 기록을 받는 즉시 메모리 버퍼에 쌓고, 버퍼가 차면 백그라운드에서 임시 파일 끝에 이어 쓰는 저장소입니다.
/// 이벤트 처리 스레드(하나)에서만 Add 를 부르며 Add 는 할당·잠금·파일 접근을 하지 않습니다.
/// 버퍼는 호출자가 준 배열 하나를 절반씩 나눠 씁니다: 한쪽을 파일에 쓰는 동안 다른 쪽에 쌓아 메모리 사용량이 배열 크기 그대로입니다.
/// 파일에 쓰는 속도가 이벤트 속도보다 느려 다른 쪽까지 차면 그 기록은 버리고 StalledDrops 로 셉니다.
/// 임시 파일이 maxBytes 에 닿으면 그 시각(호출자가 준 시각 값)을 CapStamp 에 남기고 이후 기록은 CapDrops 로 셉니다.
/// path 가 null 이면 파일 없이 배열 전체를 한 번만 채우고 (차면 버림) 지금까지의 동작과 같습니다.
public sealed class RecordSpool<T> : IDisposable where T : unmanaged
{
    private readonly T[] _buffer;
    private readonly int _half;
    private readonly string? _path;
    private readonly long _maxBytes;
    private readonly int _itemSize = Marshal.SizeOf<T>();
    private readonly object _writeGate = new();
    private int _segment;
    private int _count; // 지금 쌓는 절반의 채운 수
    private Task _pendingWrite = Task.CompletedTask;
    private long _fileItems;
    private long _total;
    private long _stalledDrops;
    private long _capDrops;
    private long _capStamp = long.MinValue;
    private bool _writeFailed;
    private bool _completed;

    /// buffer: 쌓는 배열 (spill 이면 길이 2 이상). path: 임시 파일 (null 이면 메모리 전용). maxBytes: 임시 파일의 상한.
    public RecordSpool(T[] buffer, string? path, long maxBytes)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        if (path is not null && buffer.Length < 2)
        {
            throw new ArgumentException("A spilling spool needs a buffer of at least two items.", nameof(buffer));
        }

        _buffer = buffer;
        _path = path;
        _maxBytes = maxBytes;
        _half = path is null ? buffer.Length : buffer.Length / 2;
        if (path is not null)
        {
            File.Delete(path); // 앞 플레이가 남긴 같은 이름의 파일은 이어 쓰지 않음
        }
    }

    /// 저장한 기록의 수 (버린 것은 뺌).
    public long Count => Interlocked.Read(ref _total);

    /// 파일 쓰기가 밀려 버린 기록 수.
    public long StalledDrops => Interlocked.Read(ref _stalledDrops);

    /// 파일 상한 (또는 메모리 전용 버퍼의 크기) 에 닿은 뒤 버린 기록 수.
    public long CapDrops => Interlocked.Read(ref _capDrops);

    /// 상한에 처음 닿았을 때 Add 에 넘긴 시각 값 (닿지 않았으면 null).
    public long? CapStamp => Interlocked.Read(ref _capStamp) is var stamp && stamp != long.MinValue ? stamp : null;

    /// 쓰기가 실패해 이후 기록이 파일에 남지 않았는가.
    public bool WriteFailed => Volatile.Read(ref _writeFailed);

    /// 받았지만 파일 쓰기 실패 (디스크 공간 소진 등) 로 저장하지 못한 기록 수. Complete 뒤에 확정됩니다 (받은 수 - 파일에 쓴 수).
    public long WriteFailedDrops { get; private set; }

    /// 기록 하나를 쌓습니다. 저장하지 못했으면 false. stamp 는 상한에 처음 닿을 때 CapStamp 로 남길 시각 값입니다.
    public bool Add(in T item, long stamp = 0)
    {
        if (_capStamp != long.MinValue)
        {
            _capDrops++;
            return false;
        }

        if (_path is not null && (_total + 1) * _itemSize > _maxBytes)
        {
            _capStamp = stamp; // 이 기록이 파일 상한을 넘기므로 거둠: 시각을 남기고 이후는 버림
            _capDrops++;
            return false;
        }

        if (_count == _half)
        {
            if (_path is null)
            {
                _capStamp = stamp;
                _capDrops++;
                return false;
            }

            if (!SwapSegments())
            {
                _stalledDrops++;
                return false;
            }
        }

        _buffer[(_segment * _half) + _count++] = item;
        _total++;
        return true;
    }

    // 가득 찬 절반을 백그라운드에 넘기고 다른 절반으로 바꿉니다. 앞의 쓰기가 아직 끝나지 않았으면 false.
    private bool SwapSegments()
    {
        if (!_pendingWrite.IsCompleted)
        {
            return false;
        }

        int segment = _segment;
        int count = _count;
        _pendingWrite = Task.Run(() => WriteSegment(segment, count));
        _segment ^= 1;
        _count = 0;
        return true;
    }

    private void WriteSegment(int segment, int count)
    {
        lock (_writeGate)
        {
            try
            {
                if (!_writeFailed && count > 0)
                {
                    using var stream = new FileStream(_path!, FileMode.Append, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
                    stream.Write(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(_buffer, segment * _half, count)));
                    _fileItems += count;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref _writeFailed, true);
            }
        }
    }

    /// 진행 중인 파일 쓰기가 끝나기를 기다립니다 (테스트가 쓰기 속도와 무관하게 버림 없이 쌓는 흐름을 만들 때 씀. 서비스는 부르지 않음).
    public void DrainWrites() => _pendingWrite.Wait();

    /// 쌓기를 마치고 (이후 Add 는 부르지 않음) 모든 기록을 읽을 수 있는 목록으로 돌려줍니다. 파일 전용 목록은 Dispose 때 임시 파일을 지웁니다.
    /// 파일 쓰기가 실패했으면 파일에 남은 앞부분만 돌려줍니다.
    public SpooledRecords<T> Complete()
    {
        if (_completed)
        {
            throw new InvalidOperationException("The spool was already completed.");
        }

        _completed = true;
        if (_path is null)
        {
            return new SpooledRecords<T>(new ArraySegment<T>(_buffer, 0, _count), null);
        }

        _pendingWrite.Wait();
        if (_count > 0)
        {
            WriteSegment(_segment, _count);
            _count = 0;
        }

        WriteFailedDrops = Math.Max(0, _total - _fileItems);
        return new SpooledRecords<T>(default, _path, _fileItems);
    }

    /// Complete 를 부르지 않고 버릴 때: 쓰기를 기다린 뒤 임시 파일을 지웁니다.
    public void Dispose()
    {
        if (_path is null)
        {
            return;
        }

        try
        {
            _pendingWrite.Wait();
        }
        catch (AggregateException)
        {
            // 실패한 쓰기는 이미 WriteFailed 로 남음
        }

        if (!_completed)
        {
            TryDelete(_path);
        }
    }

    internal static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 지우지 못한 임시 파일은 다음 플레이가 같은 이름을 지우고 시작함
        }
    }
}

/// RecordSpool 이 끝난 뒤의 읽기 전용 목록. 메모리 목록이거나, 임시 파일을 청크 단위로 읽는 목록입니다.
/// 앞에서 뒤로 차례로 읽는 쓰임에 맞춘 것이라 같은 청크 안의 접근은 파일을 다시 읽지 않습니다. Dispose 는 임시 파일을 지웁니다.
public sealed class SpooledRecords<T> : IReadOnlyList<T>, IDisposable where T : unmanaged
{
    private const int ChunkItems = 64 * 1024;

    private readonly ArraySegment<T> _memory;
    private readonly string? _path;
    private readonly int _itemSize = Marshal.SizeOf<T>();
    private T[]? _chunk;
    private long _chunkStart = -1;
    private int _chunkLength;
    private FileStream? _stream;

    internal SpooledRecords(ArraySegment<T> memory, string? path, long fileItems = 0)
    {
        _memory = memory;
        _path = path;
        Count = path is null ? memory.Count : (int)Math.Min(fileItems, int.MaxValue);
    }

    public int Count { get; private set; }

    /// 뒤에서 count 개를 넘는 기록을 잘라냅니다 (관찰이 끝난 시각 뒤에 들어온 기록을 버리는 데 씀).
    public void Truncate(int newCount) => Count = Math.Clamp(newCount, 0, Count);

    public T this[int index]
    {
        get
        {
            if ((uint)index >= (uint)Count)
            {
                throw new ArgumentOutOfRangeException(nameof(index));
            }

            if (_path is null)
            {
                return _memory[index];
            }

            if (_chunk is null || index < _chunkStart || index >= _chunkStart + _chunkLength)
            {
                LoadChunk(index);
            }

            return _chunk![index - (int)_chunkStart];
        }
    }

    private void LoadChunk(int index)
    {
        _chunk ??= new T[ChunkItems];
        _stream ??= new FileStream(_path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
        long start = index / ChunkItems * (long)ChunkItems;
        int length = (int)Math.Min(ChunkItems, Count - start);
        _stream.Position = start * _itemSize;
        _stream.ReadExactly(MemoryMarshal.AsBytes(new Span<T>(_chunk, 0, length)));
        (_chunkStart, _chunkLength) = (start, length);
    }

    public IEnumerator<T> GetEnumerator()
    {
        for (int i = 0; i < Count; i++)
        {
            yield return this[i];
        }
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
        if (_path is not null)
        {
            RecordSpool<T>.TryDelete(_path);
        }
    }
}
