namespace AsterCache.Core.Trace;

/// 파일 안 한 구간이 놓인 디스크 위치 (바이트). 파일 시스템 클러스터 단위 값은 조회하는 쪽이 바이트로 바꿔 줍니다.
public readonly record struct IoFileExtent(long DiskOffset, long FileOffset, long Length);

/// 끝난 뒤 디스크 읽기 요청을 파일의 (파일, 64 KiB 블록) 로 바꿉니다 (순수 로직: 파일 배치는 AddFile 로 받음).
/// 요청 하나가 구간·블록·파일 경계를 넘으면 바이트는 겹친 만큼, 지연은 바이트 비례로 나눠 총합을 보존합니다 (잔여는 누적 나눗셈이 마지막 조각으로 보냄).
/// 이벤트 시점에 파일을 아는 방법은 쓰지 않습니다: 디스크 읽기 이벤트의 IRP·파일 이름으로는 이을 수 없고 (실측), 디스크 위치를 파일 배치로 바꾸는 쪽만 통했습니다.
public sealed class IoBlockMapper
{
    public const int BlockSizeBytes = 64 * 1024;

    /// 블록 행 상한. 한 행이 곁 파일에서 약 120 B 라 상한에서 30 MB 안팎 (이전 집계의 블록 표 상한과 같은 값).
    public const int MaxBlocks = 250000;

    private const int Linked = 0;
    private const int NoFile = 1;
    private const int NotConverted = 2;
    private const int SelfRead = 3; // 서비스 자신의 읽기라 블록에 더하지 않은 것 (SelfReadFilter)

    private readonly IoRequestSnapshot _snapshot;
    private readonly int _maxBlocks;
    private readonly CancellationToken _cancellationToken;
    private readonly Dictionary<uint, DiskRequests> _byDisk = [];
    private readonly HashSet<uint> _skippedDisks = [];
    private readonly List<IoSummaryFile> _files = [];
    private readonly List<Interval> _intervals = [];
    private readonly Dictionary<(int File, long Block), BlockTotals> _blocks = [];
    private long _blockTableDropped;

    public IoBlockMapper(IoRequestSnapshot snapshot, int maxBlocks = MaxBlocks, CancellationToken cancellationToken = default)
    {
        _snapshot = snapshot;
        _maxBlocks = maxBlocks;
        _cancellationToken = cancellationToken;
        var requestsByDisk = new Dictionary<uint, List<IoRequest>>();
        foreach (IoRequest request in snapshot.Requests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Bytes <= 0 || request.Count <= 0)
            {
                continue;
            }

            if (!requestsByDisk.TryGetValue(request.Disk, out List<IoRequest>? requests))
            {
                requestsByDisk.Add(request.Disk, requests = []);
            }

            requests.Add(request);
        }

        foreach ((uint disk, List<IoRequest> requests) in requestsByDisk)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IoRequest[] sorted = [.. requests];
            Array.Sort(sorted, (left, right) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return left.Offset.CompareTo(right.Offset);
            });
            _byDisk[disk] = new DiskRequests(sorted);
        }
    }

    /// 변환하지 않는 디스크 (여러 디스크에 걸친 볼륨): 파일 구간 밖의 읽기를 "파일 구간 밖" 이 아니라 "변환 안 함" 으로 셉니다.
    public void SkipDisk(uint disk) => _skippedDisks.Add(disk);

    /// 파일 하나의 할당 구간을 더합니다. 요청이 하나도 닿지 않는 구간은 버려 메모리가 요청 수에 묶이게 합니다.
    /// convertible 이 거짓 (압축·암호화 파일) 이면 구간만 남겨 그 위치의 읽기를 "변환 안 함" 으로 셉니다.
    /// size·fileReference·mtimeTicks·changeTimeTicks 는 추적 당시의 크기·파일 ID·수정 시각·ChangeTime 입니다 (fileReference 는 요청이 닿는 파일에만 불러 파일 열기가 늘지 않음).
    public void AddFile(string path, bool changedDuringSession, bool convertible, uint disk, IEnumerable<IoFileExtent> extents, long size = -1, Func<ulong?>? fileReference = null, long mtimeTicks = -1, long changeTimeTicks = -1)
    {
        if (!_byDisk.TryGetValue(disk, out DiskRequests? requests))
        {
            return;
        }

        int file = -1;
        foreach (IoFileExtent extent in extents)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (extent.Length <= 0 || extent.DiskOffset < 0 || extent.FileOffset < 0 || extent.DiskOffset > long.MaxValue - extent.Length
                || !requests.Overlaps(extent.DiskOffset, extent.DiskOffset + extent.Length))
            {
                continue;
            }

            if (convertible && file < 0)
            {
                file = _files.Count;
                _files.Add(new IoSummaryFile(path, changedDuringSession, fileReference?.Invoke() ?? 0, size, mtimeTicks, changeTimeTicks));
            }

            _intervals.Add(new Interval(disk, extent.DiskOffset, extent.DiskOffset + extent.Length, file, extent.FileOffset));
        }
    }

    public IoSummary Build(long filesScanned, long filesChanged, long filesUnreadable, long volumesSkipped, long scanMs, bool scanIncomplete,
        CancellationToken cancellationToken = default)
    {
        CancellationToken ct = cancellationToken.CanBeCanceled ? cancellationToken : _cancellationToken;
        _intervals.Sort((a, b) =>
        {
            ct.ThrowIfCancellationRequested();
            return a.Disk != b.Disk ? a.Disk.CompareTo(b.Disk) : a.Start.CompareTo(b.Start);
        });
        IoClassTotals linked = default;
        IoClassTotals noFile = _snapshot.NoFile;
        IoClassTotals notConverted = default;
        IoClassTotals selfRead = default;
        Span<long> bytes = stackalloc long[4];
        Span<long> latency = stackalloc long[4];
        foreach (IoRequest request in _snapshot.Requests)
        {
            ct.ThrowIfCancellationRequested();
            if (request.Bytes <= 0 || request.Count <= 0)
            {
                continue;
            }

            bytes.Clear();
            latency.Clear();
            Place(request, bytes, latency, ct);
            int dominant = Linked;
            for (int kind = NoFile; kind <= SelfRead; kind++)
            {
                dominant = bytes[kind] > bytes[dominant] ? kind : dominant;
            }

            linked = linked.Plus(dominant == Linked ? request.Count : 0, bytes[Linked] * request.Count, latency[Linked]);
            noFile = noFile.Plus(dominant == NoFile ? request.Count : 0, bytes[NoFile] * request.Count, latency[NoFile]);
            notConverted = notConverted.Plus(dominant == NotConverted ? request.Count : 0, bytes[NotConverted] * request.Count, latency[NotConverted]);
            selfRead = selfRead.Plus(dominant == SelfRead ? request.Count : 0, bytes[SelfRead] * request.Count, latency[SelfRead]);
        }

        var rows = new List<IoSummaryRow>(_blocks.Count);
        foreach (((int file, long block), BlockTotals totals) in _blocks)
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(new IoSummaryRow(file, block, totals.Requests, totals.Bytes, totals.LatencySumUs, totals.LatencyMaxUs, totals.FirstSessionUs, totals.PagingRequests));
        }

        rows.Sort((a, b) =>
        {
            ct.ThrowIfCancellationRequested();
            return a.FileNumber != b.FileNumber ? a.FileNumber.CompareTo(b.FileNumber) : a.BlockNumber.CompareTo(b.BlockNumber);
        });
        ct.ThrowIfCancellationRequested();
        var quality = new IoSummaryQuality(
            _snapshot.Total, _snapshot.LatencyMaxUs, linked, _snapshot.OtherDisk, noFile, notConverted, _snapshot.Dropped,
            _snapshot.PagingReads, _snapshot.PagingBytes, _snapshot.EventsLost, _blockTableDropped,
            filesScanned, filesChanged, filesUnreadable, volumesSkipped, scanMs, scanIncomplete,
            _snapshot.ReadModeFilesDropped, _snapshot.ReadModeReadsUnnamed, _snapshot.ReadModeFlags, _snapshot.ReadModeFlagsOther, _snapshot.EndedAtUtc,
            _snapshot.ReadModeDroppedRequests, _snapshot.ReadModeFilesDroppedExact, selfRead);
        long? zero = _snapshot.RawTraceZeroUs is { } z && Math.Abs(z) <= long.MaxValue / TimeSpan.TicksPerMicrosecond ? z : null;
        return new IoSummary(_snapshot.ObservedAtUtc, _snapshot.EndedAtUtc, _snapshot.RawWindows, quality, _files, rows, Guid.NewGuid().ToString("N"),
            null, zero, zero is { } at ? _snapshot.ObservedAtUtc.AddTicks(at * TimeSpan.TicksPerMicrosecond) : null, _snapshot.ReadModes ?? [], _snapshot.TargetStartsUs, _snapshot.WriteFiles);
    }

    /// 파일 배치 조회가 끝난 뒤 읽기별 기록에 쓸 매핑 표를 만듭니다. 플레이 중 바뀐 파일의 구간은 읽을 때의 배치를 검증할 수 없어 파일에 잇지 않습니다 (FileNumber -1).
    public IoReadLayout ReadLayout(CancellationToken cancellationToken = default)
    {
        var ranges = new List<IoReadLayoutRange>(_intervals.Count);
        foreach (Interval interval in _intervals)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ranges.Add(new IoReadLayoutRange(interval.Disk, interval.Start, interval.FileStart, interval.End - interval.Start,
                interval.File >= 0 && !_files[interval.File].ChangedDuringSession ? interval.File : -1));
        }

        return new IoReadLayout([.. _files], ranges);
    }

    // 요청 하나를 위치 순으로 걸으며 분류 (바이트·지연 누적) 하고 파일에 닿은 부분은 블록에 더합니다.
    private void Place(IoRequest request, Span<long> bytes, Span<long> latency, CancellationToken cancellationToken)
    {
        long position = request.Offset;
        long end = request.Offset + request.Bytes;
        long consumed = 0;
        while (position < end)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int index = LastAtOrBefore(request.Disk, position);
            int kind;
            long part;
            if (index >= 0 && _intervals[index].Disk == request.Disk && position < _intervals[index].End)
            {
                Interval interval = _intervals[index];
                part = Math.Min(end, interval.End) - position;
                kind = interval.File >= 0 ? Linked : NotConverted;
                if (interval.File >= 0)
                {
                    long fileOffset = interval.FileStart + (position - interval.Start);
                    if (IsSelfRead(request, interval.File, fileOffset, part))
                    {
                        kind = SelfRead;
                    }
                    else
                    {
                        AddBlocks(interval.File, fileOffset, part, request, consumed, cancellationToken);
                    }
                }
            }
            else
            {
                long next = index + 1 < _intervals.Count && _intervals[index + 1].Disk == request.Disk ? _intervals[index + 1].Start : long.MaxValue;
                part = Math.Min(end, next) - position;
                kind = _skippedDisks.Contains(request.Disk) ? NotConverted : NoFile;
            }

            bytes[kind] += part;
            latency[kind] += LatencyUpTo(request, consumed + part) - LatencyUpTo(request, consumed);
            consumed += part;
            position += part;
        }
    }

    // 서비스가 그 시각에 그 구간을 읽었고 게임은 읽지 않은 디스크 읽기. 원시 기록 창 안의 읽기만 봅니다: 게임 읽기가 추적 기록에 남는 때만 "게임이 같이 읽었는가" 를 확인할 수 있고, 창 밖에서는 확인할 수 없어 남깁니다.
    // 그리고 이 요청이 한 번만 (Count 1) 있고 모두 페이징 읽기일 때만 봅니다:
    // 같은 위치를 두 번 읽었으면 게임의 읽기가 섞였을 수 있고, 페이징이 아닌 읽기는 캐시를 거치지 않은 게임의 읽기입니다 (서비스의 버퍼드·매핑 읽기는 페이징으로 내려감).
    private bool IsSelfRead(IoRequest request, int file, long fileOffset, long length) =>
        _snapshot.SelfReads is { } filter && request.Count == 1 && request.PagingCount == 1 && InRawWindow(request.FirstSessionUs)
        && filter.IsSelf(_files[file].Path, fileOffset, length, request.FirstSessionUs);

    private bool InRawWindow(long sessionUs) => _snapshot.RawWindows.Any(w => sessionUs >= w.StartedUs && sessionUs <= w.EndedUs);

    private void AddBlocks(int file, long fileOffset, long length, IoRequest request, long consumed, CancellationToken cancellationToken)
    {
        long position = fileOffset;
        long remaining = length;
        while (remaining > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long block = position / BlockSizeBytes;
            long piece = Math.Min(remaining, (block + 1) * BlockSizeBytes - position);
            long latency = LatencyUpTo(request, consumed + piece) - LatencyUpTo(request, consumed);
            if (_blocks.TryGetValue((file, block), out BlockTotals? totals))
            {
                totals.Add(request, piece, latency);
            }
            else if (_blocks.Count < _maxBlocks)
            {
                totals = new BlockTotals();
                totals.Add(request, piece, latency);
                _blocks.Add((file, block), totals);
            }
            else
            {
                _blockTableDropped++; // 넘친 블록은 0회로 취급하지 않고 건수를 남김
            }

            position += piece;
            remaining -= piece;
            consumed += piece;
        }
    }

    // 요청 앞쪽 x 바이트까지의 지연 시간 (누적 나눗셈이라 조각 합이 지연 합과 정확히 같음).
    private static long LatencyUpTo(IoRequest request, long x) => (long)((Int128)request.LatencySumUs * x / request.Bytes);

    // (디스크, 시작) 이 (disk, position) 이하인 마지막 구간의 위치, 없으면 -1.
    private int LastAtOrBefore(uint disk, long position)
    {
        int low = 0;
        int high = _intervals.Count - 1;
        int found = -1;
        while (low <= high)
        {
            int mid = low + ((high - low) / 2);
            Interval interval = _intervals[mid];
            if (interval.Disk < disk || (interval.Disk == disk && interval.Start <= position))
            {
                found = mid;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        return found;
    }

    private readonly record struct Interval(uint Disk, long Start, long End, int File, long FileStart);

    /// 디스크 하나의 요청을 시작 순으로 놓고 앞에서부터 가장 늦은 끝을 쌓아 둔 표: 어떤 구간에 닿는 요청이 있는지 이진 탐색 한 번으로 압니다.
    private sealed class DiskRequests
    {
        private readonly long[] _starts;
        private readonly long[] _maxEnds;

        public DiskRequests(IoRequest[] sorted)
        {
            _starts = new long[sorted.Length];
            _maxEnds = new long[sorted.Length];
            long maxEnd = 0;
            for (int i = 0; i < sorted.Length; i++)
            {
                _starts[i] = sorted[i].Offset;
                maxEnd = Math.Max(maxEnd, sorted[i].Offset + sorted[i].Bytes);
                _maxEnds[i] = maxEnd;
            }
        }

        public bool Overlaps(long start, long end)
        {
            int low = 0;
            int high = _starts.Length;
            while (low < high)
            {
                int mid = low + ((high - low) / 2);
                if (_starts[mid] < end)
                {
                    low = mid + 1;
                }
                else
                {
                    high = mid;
                }
            }

            return low > 0 && _maxEnds[low - 1] > start;
        }
    }

    private sealed class BlockTotals
    {
        public long Requests;
        public long Bytes;
        public long LatencySumUs;
        public long LatencyMaxUs;
        public long FirstSessionUs = long.MaxValue;
        public long PagingRequests;

        public void Add(IoRequest request, long bytes, long latencyUs)
        {
            Requests += request.Count;
            Bytes += bytes * request.Count;
            LatencySumUs += latencyUs;
            LatencyMaxUs = Math.Max(LatencyMaxUs, request.LatencyMaxUs);
            FirstSessionUs = Math.Min(FirstSessionUs, request.FirstSessionUs);
            PagingRequests += request.PagingCount;
        }
    }
}
