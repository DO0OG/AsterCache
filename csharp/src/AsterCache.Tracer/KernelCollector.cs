using System.Diagnostics;
using AsterCache.Core.Trace;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;

namespace AsterCache.Tracer;

/// 커널 파서 이벤트 → 대상 프로세스 트리의 TraceRecord. EtlReader (파일) 와 LiveSession (실시간) 이 함께 씁니다.
/// 파일 이름은 직접 짠 표로 풉니다: FileIOName / FileIOFileCreate / FileIOFileRundown 은 FileKey, FileIOCreate 는 FileObject 를 열쇠로 삼습니다.
/// 읽기는 FileKey 이름이 이미 있으면 그것을, 없으면 Finish 에서 (정리 (rundown) 이벤트는 세션 끝에 옴) FileKey 이름을 먼저, 없으면 읽을 때의 FileObject 이름을 씁니다.
/// FileObject 주소는 닫힌 뒤 다른 파일에 재사용되고 이벤트가 유실되면 옛 이름이 남으므로, 실제 .etl 로 확인한 대로 FileKey 이름을 우선합니다.
/// 실시간 리스너에는 이 기록 규칙과 따로, 읽는 순간 FileKey → 열려 있는 FileObject 이름으로 바로 알리고 (OnRead), 그래도 모르면 이름이 올 때 늦게 알립니다 (OnLateRead). 기록 (Finish) 은 이 때문에 달라지지 않습니다.
internal sealed class KernelCollector
{
    private const int IrpPagingIo = 0x02; // IrpFlags 의 페이징 읽기 비트 (TraceEvent 열거형 이름은 Windows 이름과 어긋나 값으로 판정)
    private const int MaxPendingReadModeGroups = IoSummaryCollector.MaxReadModeFiles;
    // 등록 실행 파일 시작 시각 기록 상한 (맵 로드마다 재시작하는 게임도 하루 플레이에 수십 번이라 넉넉한 값).
    private const int MaxTargetStarts = 512;
    // 원시 기록 동결 뒤 읽기 방식 집계용 FileKey·FileObject 이름 표 상한.
    private const int MaxReadModeNames = 1 << 18;

    private readonly object _rawLock = new();
    private readonly ProcessTree _tree;
    private readonly DevicePaths _devices;
    private readonly FileNames _names;
    private readonly List<TraceRecord> _records = [];
    private readonly List<(int Index, ulong Key, string? ObjName)> _pending = [];
    private readonly Dictionary<PendingReadModeKey, PendingReadModeTotals> _pendingReadModes = [];
    private List<TraceRecord>? _frozenRecords;
    private volatile bool _rawFrozen; // 원시 기록 확정 뒤에는 읽기 방식 집계에 필요한 이름·프로세스 추적만 계속
    private bool _readModesFlushed;
    private readonly HashSet<ulong> _written = []; // 이미 쓰기로 기록한 FileKey (쓰기 이벤트는 많아서 파일마다 한 번만)
    private readonly ReadWindow _window = new(); // 닫힌 구간의 읽기·쓰기는 기록하지 않음 (이름·프로세스 이벤트는 계속 처리)
    private volatile LiveListener? _listener; // 첫 구간이 끝나면 Pause 가 뗌
    private volatile int _active;
    private volatile bool _sawTarget;
    private readonly IoSummaryCollector? _ioSummary;
    private readonly PerReadBufferLease? _perReadLease; // 서비스 전체 예산에서 받은 버퍼, 예산이 없으면 null (그 경우 기록하지 못한 건수만 셈)
    private readonly RecordSpool<PerReadDiskRead>? _perReadSpool; // 버퍼를 절반씩 번갈아 임시 파일에 흘려 써서 플레이 전체를 담음 (파일 경로가 없으면 버퍼가 찰 때까지만)
    private readonly FileEventCollector? _fileEvents;
    private readonly LostSecondTracker _lostSeconds = new();
    private long _perReadDropped;
    private readonly DiskIoSeries? _diskIo; // 게임 디스크의 쓰기·읽기·플러시 완료 초별 집계 (입출력 요약을 켠 세션에서만, 이벤트는 처리 스레드 하나에서만 옴)
    private readonly DiskRequestRing? _requestRing;
    private readonly DateTimeOffset _originUtc;
    private readonly List<IoSummaryWindow> _rawWindows = [];
    private readonly List<long> _targetStartsUs = [];
    private long? _rawWindowStartedUs;
    private long _observationEndUtcTicks;
    private long _observationEndTick = long.MaxValue;
    private string? _observationStopReason;

    public KernelCollector(KernelTraceEventParser kernel, IReadOnlyCollection<string> exeNames, DevicePaths devices, LiveListener? listener = null,
        IoSummaryCollector? ioSummary = null, DiskRequestRing? requestRing = null, PerReadBufferBudget? perReadBudget = null,
        bool recordRaw = true, bool trackFiles = true, string? perReadSpillPath = null, string? fileEventSpillPath = null)
        : this(exeNames, devices, listener, ioSummary, requestRing, perReadBudget, recordRaw: recordRaw, perReadSpillPath: perReadSpillPath, fileEventSpillPath: fileEventSpillPath)
    {
        kernel.ProcessStart += d => OnProcessStart(d, alreadyRunning: false);
        kernel.ProcessDCStart += d => OnProcessStart(d, alreadyRunning: true); // 세션 시작 때 이미 실행 중이던 프로세스
        kernel.ProcessStop += d => StopProcess(d.TimeStamp, d.ProcessID);
        if (trackFiles)
        {
            kernel.FileIOName += d => NameKey(d.FileKey, d.FileName);
            kernel.FileIOFileCreate += d => NameKey(d.FileKey, d.FileName);
            kernel.FileIOFileRundown += d => NameKey(d.FileKey, d.FileName);
            kernel.FileIOCreate += d => OpenFile(d.ProcessID, d.FileObject, d.FileName, unchecked((uint)d.CreateOptions));
            kernel.FileIOClose += d => CloseObject(d.FileObject);
            kernel.FileIORead += d => AddRead(d.TimeStamp, d.ProcessID, d.FileKey, d.FileObject, d.Offset, d.IoSize, unchecked((uint)d.IoFlags));
            kernel.FileIOWrite += d => AddWrite(d.TimeStamp, d.ProcessID, d.FileKey, d.FileObject, d.Offset, d.IoSize, unchecked((uint)d.IoFlags));
        }
        if (_fileEvents is { } fileEvents)
        {
            // 파일 이름·열기·읽기 요청과 완료·닫기: 대상 프로세스의 것만 담음 (위의 원시 기록·집계 경로와 따로 같은 이벤트를 받음)
            kernel.FileIOName += d => fileEvents.OnName(d.FileKey, d.FileName);
            kernel.FileIOFileCreate += d => fileEvents.OnName(d.FileKey, d.FileName);
            kernel.FileIOFileRundown += d => fileEvents.OnName(d.FileKey, d.FileName);
            kernel.FileIOCreate += d => fileEvents.OnCreate(QpcOf(d), d.ProcessID, d.FileObject, d.FileName, unchecked((uint)d.CreateOptions), unchecked((uint)d.ShareAccess), unchecked((uint)d.CreateDisposition));
            kernel.FileIORead += d => fileEvents.OnRead(QpcOf(d), d.ProcessID, d.IrpPtr, d.FileObject, d.FileKey, d.Offset, d.IoSize, unchecked((uint)d.IoFlags));
            kernel.FileIOOperationEnd += d => fileEvents.OnOperationEnd(QpcOf(d), d.IrpPtr, d.NtStatus, d.ExtraInfo);
            kernel.FileIOClose += d => fileEvents.OnClose(QpcOf(d), d.FileObject);
        }

        if (_ioSummary is not null)
        {
            kernel.DiskIORead += d => AddDiskRead(d.DiskNumber, d.ByteOffset, d.TransferSize, d.ElapsedTimeMSec, d.TimeStamp,
                ((int)d.IrpFlags & IrpPagingIo) != 0, d.ProcessID, QpcOf(d), unchecked((uint)d.IrpFlags));
            kernel.DiskIOWrite += d => AddDiskWrite(d.DiskNumber, d.ProcessID, d.TransferSize, d.ElapsedTimeMSec, d.TimeStamp, QpcOf(d));
            kernel.DiskIOFlushBuffers += d => AddDiskFlush(d.DiskNumber, d.TimeStamp, QpcOf(d));
        }
    }

    /// 이벤트 파서 없이 만드는 쪽 (테스트가 이벤트 처리 메서드를 직접 부름).
    internal KernelCollector(IReadOnlyCollection<string> exeNames, DevicePaths devices, LiveListener? listener = null, IoSummaryCollector? ioSummary = null,
        DiskRequestRing? requestRing = null, PerReadBufferBudget? perReadBudget = null, int maxPerReadReads = PerReadDiskReadLogStore.MaxBufferedReads,
        bool recordRaw = true, string? perReadSpillPath = null, string? fileEventSpillPath = null, long perReadSpillMaxBytes = PerReadDiskReadLogStore.MaxFileBytes,
        long fileEventSpillMaxBytes = FileEventLogStore.MaxFileBytes)
    {
        if (maxPerReadReads < 0 || maxPerReadReads > PerReadDiskReadLogStore.MaxBufferedReads)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPerReadReads));
        }

        _tree = new ProcessTree(exeNames, trackAttribution: ioSummary is not null);
        _rawFrozen = !recordRaw;
        _devices = devices;
        _listener = listener;
        _ioSummary = ioSummary;
        _perReadLease = ioSummary is null ? null : (perReadBudget ?? new PerReadBufferBudget()).TryAcquire(maxPerReadReads);
        if (_perReadLease is { Records.Length: > 0 } lease)
        {
            _perReadSpool = new RecordSpool<PerReadDiskRead>(lease.Records, lease.Records.Length >= 2 ? perReadSpillPath : null, perReadSpillMaxBytes);
        }

        if (ioSummary is not null && fileEventSpillPath is not null)
        {
            _fileEvents = new FileEventCollector(
                new RecordSpool<FileEventRecord>(new FileEventRecord[FileEventBufferItems], fileEventSpillPath, fileEventSpillMaxBytes), _tree, name => _devices.ToDosPath(name));
        }

        _requestRing = requestRing;
        _originUtc = ioSummary?.ObservedAtUtc ?? DateTimeOffset.UtcNow;
        _diskIo = ioSummary is null ? null : new DiskIoSeries(_originUtc, ioSummary.GameDiskNumbers, Environment.ProcessId, _tree.IsTarget, requestRing);
        _rawWindowStartedUs = _ioSummary is null ? null : 0;
        _names = new FileNames((name, offset, size) => _listener?.OnLateRead?.Invoke(_devices.ToDosPath(name), offset, size));
    }

    // 파일 이벤트 버퍼 (48 바이트 × 약 35 만 건 = 16 MiB): 읽기별 기록 버퍼와 같은 크기
    private const int FileEventBufferItems = 16 * 1024 * 1024 / FileEventLogStore.RecordSize;

    /// ETW 세션이 잃은 이벤트 수의 누계를 받아 (주기적으로 부름) 유실이 생긴 초를 남깁니다.
    public void NoteEventsLost(long total) => _lostSeconds.Note((long)(DateTimeOffset.UtcNow - _originUtc).TotalSeconds, total);

    /// 읽기별 기록의 파일 쓰기가 끝나기를 기다립니다 (테스트 전용).
    internal void DrainPerReadWrites() => _perReadSpool?.DrainWrites();

    /// 유실이 생긴 초와 그 초의 증가분.
    public LostSecondTracker LostSeconds => _lostSeconds;

    /// 이름을 끝내 못 찾은 읽기 수 (Finish 뒤에 읽음).
    public int Unresolved { get; private set; }

    /// 대상 프로세스 트리가 지금 하나라도 살아 있는가 / 한 번이라도 본 적이 있는가 (다른 스레드에서 읽음).
    public bool TargetsActive => _active > 0;

    public bool SawTarget => _sawTarget;

    /// 실시간 알림 수: 읽는 순간 이름이 풀린 읽기 / 이름이 늦게 와서 늦게 알린 읽기 (Stop 뒤에 읽음).
    public long ResolvedReads => _names.Resolved;

    public long LateReads => _names.Late;

    /// 읽기 수집을 멈추고 (세션·이름표·프로세스 추적은 그대로) 실시간 알림을 뗍니다. 알림은 첫 구간에서만 쓰입니다.
    /// 처리 스레드가 이미 잡은 알림은 뗀 뒤 몇 건 더 나갈 수 있음 (학습 요약 수치가 한두 건 어긋날 수 있을 뿐 해롭지 않음).
    public void Pause()
    {
        Pause(DateTimeOffset.UtcNow);
    }

    internal void Pause(DateTimeOffset atUtc)
    {
        lock (_rawLock)
        {
            CloseRawWindow(atUtc);
            _window.Close();
            _listener = null;
        }
    }

    public void Resume()
    {
        Resume(DateTimeOffset.UtcNow);
    }

    internal void Resume(DateTimeOffset atUtc)
    {
        lock (_rawLock)
        {
            _rawWindowStartedUs = _ioSummary is null ? null : Math.Max(0, SessionTimeUs(atUtc));
            _window.Reopen();
        }
    }

    /// 처리 스레드가 끝난 뒤에 부릅니다: 요청 표와 총계를 내줍니다 (파일·블록으로의 변환은 IoBlockMapper 가 따로).
    /// observedUntilUtc: 세션을 멈춘 시각 (초별 쓰기 집계의 관찰 끝, 없으면 endedAtUtc). 멈춘 뒤 처리 스레드가 끝나기까지의 시간은 관찰한 구간이 아님.
    public IoRequestSnapshot? FinishIoRequests(DateTimeOffset endedAtUtc, long eventsLost, DateTimeOffset? observedUntilUtc = null)
    {
        if (_ioSummary is null)
        {
            return null;
        }

        lock (_rawLock)
        {
            DateTimeOffset observationEndUtc = ObservationEndUtc(endedAtUtc);
            CloseRawWindow(observationEndUtc);
            FlushPendingReadModes();
            DiskIoSeriesSnapshot? diskIo = _diskIo?.Snapshot(ObservationEndUtc(observedUntilUtc ?? endedAtUtc), eventsLost);
            if (diskIo is not null && Interlocked.Read(ref _observationEndUtcTicks) > 0)
            {
                // 이미 집계한 초별 행도 관찰 종료 시각으로 다시 거름: 종료가 속한 초까지만 남김 (그 뒤 초의 이벤트는 저장하지 않음)
                long lastSecond = (long)(new DateTimeOffset(Interlocked.Read(ref _observationEndUtcTicks), TimeSpan.Zero) - diskIo.OriginUtc).TotalSeconds;
                diskIo = diskIo with { Rows = [.. diskIo.Rows.Where(row => row.T <= lastSecond)] };
            }

            if (diskIo is not null)
            {
                diskIo = diskIo with { StopReason = Volatile.Read(ref _observationStopReason) ?? _requestRing?.StopReason };
            }

            return _ioSummary.Snapshot(observationEndUtc, _rawWindows, eventsLost, RawTraceZeroUs) with
            {
                TargetStartsUs = [.. _targetStartsUs],
                DiskIo = diskIo,
            };
        }
    }

    /// 처리 스레드가 끝난 뒤 개별 읽기 완료를 내줍니다. 원시 기록 창과 관계없이 세션 전체에서 모읍니다.
    public PerReadDiskReadSnapshot? FinishPerReadDiskReads(DateTimeOffset endedAtUtc)
    {
        if (_ioSummary is null)
        {
            return null;
        }

        DateTimeOffset observationEndUtc = ObservationEndUtc(endedAtUtc);
        long endTick = Interlocked.Read(ref _observationEndTick);
        if (_perReadSpool is not { } spool)
        {
            return new PerReadDiskReadSnapshot(_originUtc, observationEndUtc, [], _perReadDropped, _perReadLease);
        }

        SpooledRecords<PerReadDiskRead> reads = spool.Complete();
        // 관찰이 끝난 시각 뒤에 들어온 기록은 뒤에서부터 잘라냄 (완료 순서가 거의 시각 순이라 뒤쪽만 보면 됨)
        // 한계: 여기서는 끝쪽만 잘라냄. 목록 중간에 섞인 종료 이후 행은 저장 단계 (읽기별 기록·파일 이벤트 기록 쓰기) 가 관찰 종료 틱으로 다시 거름
        if (endTick != long.MaxValue)
        {
            int keep = reads.Count;
            while (keep > 0 && reads[keep - 1].CompletionTimestamp > endTick)
            {
                keep--;
            }

            reads.Truncate(keep);
        }

        return new PerReadDiskReadSnapshot(_originUtc, observationEndUtc, reads, _perReadDropped + spool.StalledDrops + spool.CapDrops + spool.WriteFailedDrops, _perReadLease, spool.CapStamp,
            endTick == long.MaxValue ? null : endTick); // 파일 쓰기 실패로 저장하지 못한 읽기도 누락 수에 포함
    }

    /// 처리 스레드가 끝난 뒤 파일 수준 이벤트를 내줍니다 (파일 이벤트를 켜지 않았으면 null).
    public FileEventSnapshot? FinishFileEvents()
    {
        if (_fileEvents is not { } events)
        {
            return null;
        }

        SpooledRecords<FileEventRecord> records = events.Complete(out long withoutCompletion);
        long endTick = Interlocked.Read(ref _observationEndTick);
        if (endTick != long.MaxValue)
        {
            int keep = records.Count;
            while (keep > 0 && records[keep - 1].Qpc > endTick)
            {
                keep--;
            }

            records.Truncate(keep);
        }

        return new FileEventSnapshot(records, events.Names, (ulong)(events.Spool.StalledDrops + events.Spool.CapDrops + events.Spool.WriteFailedDrops), events.Spool.CapStamp, withoutCompletion,
            endTick == long.MaxValue ? null : endTick, events.CompletionUnknownReads);
    }

    /// 게임 프로세스가 사라진 시각 이후의 완료 이벤트를 플레이 진단에서 제외합니다.
    public void StopObservationAt(DateTimeOffset endedAtUtc, long endedAtTick, string reason)
    {
        if (Interlocked.CompareExchange(ref _observationEndTick, endedAtTick, long.MaxValue) == long.MaxValue)
        {
            Interlocked.Exchange(ref _observationEndUtcTicks, endedAtUtc.ToUniversalTime().UtcDateTime.Ticks);
            Volatile.Write(ref _observationStopReason, reason);
            _fileEvents?.StopObservationAt(endedAtTick);
            _requestRing?.Close(endedAtTick, reason);
        }
    }

    private DateTimeOffset ObservationEndUtc(DateTimeOffset fallback)
    {
        long ticks = Interlocked.Read(ref _observationEndUtcTicks);
        return ticks > 0 && ticks <= fallback.ToUniversalTime().UtcDateTime.Ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : fallback.ToUniversalTime();
    }

    /// 읽기별 기록을 더 쓰지 않게 됐을 때 (스냅샷을 내주기 전에 세션이 정리되는 경우) 버퍼 예산을 돌려줍니다.
    public void ReleasePerReadBuffer()
    {
        _perReadSpool?.Dispose();
        _fileEvents?.Spool.Dispose();
        _perReadLease?.Release();
    }

    /// 지난 호출 뒤 구간이 받은 읽기 집계를 읽고 비웁니다 (EventsLost 는 세션이 채움).
    public WindowStats TakeWindowStats()
    {
        return new WindowStats(_window.Take(), _active, 0);
    }

    /// 이름 표 크기와 모은 기록 수 (세션이 긴 만큼 메모리를 재 보는 용도, Stop 뒤에 읽음).
    public (int Names, int Records) Footprint
    {
        get
        {
            lock (_rawLock)
            {
                return (_names.Count, _records.Count);
            }
        }
    }

    /// 서비스가 등록 실행 파일의 시작을 감지해 이 세션을 열었음: 그 시작은 세션에 이미 실행 중이던 프로세스 (DCStart) 로 들어와 기록에서 제외되므로 관찰 시작 (0) 의 시작으로 넣습니다.
    internal void NoteTriggerStart()
    {
        if (_ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            if (_targetStartsUs.Count < MaxTargetStarts && !_targetStartsUs.Contains(0))
            {
                _targetStartsUs.Add(0);
            }
        }
    }

    public long? RawTraceZeroUs { get; private set; }

    public void FreezeRawRecords()
    {
        lock (_rawLock)
        {
            if (_rawFrozen)
            {
                return;
            }

            _frozenRecords = FinishRecords();
            DateTime? rawStart = _records.Count == 0 ? null : _records[0].Time;
            RawTraceZeroUs = rawStart is { } start ? SessionTimeUs(start) : null;
            _records.Clear();
            _pending.Clear();
            if (_ioSummary is not null)
            {
                _names.LimitNewEntriesAfterFreeze(MaxReadModeNames);
            }

            _rawFrozen = true;
        }
    }

    public List<TraceRecord> Finish()
    {
        lock (_rawLock)
        {
            if (_frozenRecords is not null)
            {
                return [.. _frozenRecords];
            }

            List<TraceRecord> records = FinishRecords();
            if (_ioSummary is not null && RawTraceZeroUs is null && _records.Count > 0)
            {
                RawTraceZeroUs = SessionTimeUs(_records[0].Time);
            }

            return records;
        }
    }

    private List<TraceRecord> FinishRecords()
    {
        var dropped = new HashSet<int>();
        foreach ((int index, ulong key, string? objName) in _pending)
        {
            string? name = _names.Settle(key, objName);
            if (name is null)
            {
                dropped.Add(index);
                if (_records[index].Kind == RecordKind.Read)
                {
                    Unresolved++; // 쓰기 기록의 미해결은 읽기 손실이 아니므로 세지 않음
                }
            }
            else
            {
                _records[index] = _records[index] with { Path = name };
            }
        }

        var result = new List<TraceRecord>(_records.Count - dropped.Count);
        for (int i = 0; i < _records.Count; i++)
        {
            if (dropped.Contains(i))
            {
                continue;
            }

            TraceRecord r = _records[i];
            result.Add(r.Kind is RecordKind.Read or RecordKind.Write ? r with { Path = _devices.ToDosPath(r.Path) } : r);
        }

        return result;
    }

    private void OnProcessStart(ProcessTraceData d, bool alreadyRunning)
    {
        // 짧은 ImageFileName (15자) 보다 전체 경로가 있으면 그것을, 없으면 명령줄 첫 토큰을 먼저 씁니다.
        string image = !string.IsNullOrEmpty(d.KernelImageFileName) ? d.KernelImageFileName
            : !string.IsNullOrEmpty(d.CommandLine) ? FirstToken(d.CommandLine)
            : d.ImageFileName ?? "";
        StartProcess(d.TimeStamp, d.ProcessID, d.ParentID, image, alreadyRunning);
    }

    internal void StartProcess(DateTime time, int pid, int parentPid, string image, bool alreadyRunning = false)
    {
        if (_rawFrozen && _ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            if (_ioSummary is not null && !alreadyRunning && _targetStartsUs.Count < MaxTargetStarts && _tree.IsRegistered(image))
            {
                _targetStartsUs.Add(Math.Max(0, SessionTimeUs(time))); // 맵 로드 때 다시 뜨는 실행 파일의 시각 (집계가 로드 구간을 가르는 기준)
            }

            if (_tree.Start(pid, parentPid, image))
            {
                _sawTarget = true;
            }

            _diskIo?.StartProcess(pid, image, alreadyRunning ? long.MinValue : SessionTimeUs(time)); // 쓰기 주체의 이름 표 (PID 재사용은 새 시작이 앞 항목을 바꿈)

            _active = _tree.ActiveCount;
            if (!_rawFrozen)
            {
                _records.Add(TraceRecord.Start(time, pid, parentPid, image));
            }
        }
    }

    internal void StopProcess(DateTime time, int pid)
    {
        if (_rawFrozen && _ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            bool target = _tree.IsTarget(pid);
            _tree.Stop(pid);
            _diskIo?.StopProcess(pid);
            _active = _tree.ActiveCount;
            if (target && !_rawFrozen)
            {
                _records.Add(TraceRecord.Stop(time, pid)); // 대상이 아닌 프로세스의 종료는 TraceBuilder 에서도 할 일이 없어 담지 않음
            }
        }
    }

    internal void NameKey(ulong key, string? name)
    {
        if (_rawFrozen && _ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            _names.NameKey(key, name);
        }
    }

    internal void CloseObject(ulong fileObject)
    {
        if (_rawFrozen && _ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            _names.CloseObject(fileObject);
        }
    }

    internal void OpenFile(int pid, ulong fileObject, string? name, uint createOptions = 0)
    {
        if (_rawFrozen && _ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            _names.NameObject(fileObject, name);
            if (_ioSummary is not null && createOptions != 0 && !string.IsNullOrEmpty(name) && _tree.IsTarget(pid))
            {
                _ioSummary.AddOpen(_devices.ToDosPath(name), createOptions); // 열 때 준 옵션 (순차·임의 접근·캐시 없음): 입출력 요약의 파일별 읽기 방식에 붙음
            }

            if (!_rawFrozen && _listener is { } listener && !string.IsNullOrEmpty(name) && _tree.IsTarget(pid))
            {
                listener.OnOpen(_devices.ToDosPath(name));
            }
        }
    }

    internal void AddRead(DateTime time, int pid, ulong key, ulong fileObject, long offset, long size, uint ioFlags = 0)
    {
        if (_rawFrozen && _ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            if ((_rawFrozen && _ioSummary is null) || !_tree.IsTarget(pid))
            {
                return;
            }

            bool recordRaw = !_rawFrozen && _window.IsOpen;
            (string? name, string? fallback) = _names.AtRead(key, fileObject);
            if (_ioSummary is not null)
            {
                if (name is not null)
                {
                    _ioSummary.AddProcessRead(_devices.ToDosPath(name), 1, size, ioFlags);
                }
                else
                {
                    AddPendingReadMode(key, fallback, size, ioFlags);
                }
            }

            if (!recordRaw)
            {
                return;
            }

            _window.Count();
            if (name is null)
            {
                _pending.Add((_records.Count, key, fallback));
            }

            if (_listener is { } listener && _names.ResolveNow(key, fileObject, offset, size) is { } live)
            {
                listener.OnRead(_devices.ToDosPath(live), offset, size); // 못 푼 읽기는 FileNames 가 보류했다가 이름이 오면 OnLateRead 로 알림
            }

            _records.Add(TraceRecord.Read(time, pid, name ?? "", offset, size));
        }
    }

    /// 디스크 읽기 완료: 요청 표와 미리 잡아 둔 버퍼만 갱신합니다 (처리 스레드 하나에서만 오고, 할당·잠금·파일 접근은 하지 않음).
    internal void AddDiskRead(int diskNumber, long byteOffset, long bytes, double elapsedMilliseconds, DateTime time, bool paging, int pid = -1, long qpc = 0,
        uint irpFlags = 0)
    {
        if (qpc != 0 && qpc > Interlocked.Read(ref _observationEndTick))
        {
            return;
        }

        long latencyUs = ToMicroseconds(elapsedMilliseconds);
        long timeUs = SessionTimeUs(time);
        uint disk = diskNumber >= 0 ? (uint)diskNumber : uint.MaxValue;
        if (_ioSummary is { } summary && summary.AddDiskRead(disk, byteOffset, bytes, latencyUs, timeUs, paging))
        {
            // TraceEvent 는 길이를 int 로 주므로 0x80000000 이상은 음수로 옴: 부호 없는 값으로 되돌려 적음
            long length = bytes is < 0 and >= int.MinValue ? bytes + (1L << 32) : bytes;
            if (_perReadSpool is { } spool && length is >= 0 and <= uint.MaxValue)
            {
                if (paging)
                {
                    irpFlags |= IrpPagingIo;
                }

                _ = spool.Add(new PerReadDiskRead(qpc, byteOffset, disk, (uint)length,
                    (uint)Math.Clamp(latencyUs, 0, uint.MaxValue), irpFlags, _tree.Attribution(pid)), qpc); // 못 담은 기록은 스풀이 쓰기 지연·상한으로 세어 둠
            }
            else if (_perReadDropped < long.MaxValue)
            {
                _perReadDropped++;
            }
        }

        _diskIo?.AddRead(diskNumber, pid, latencyUs, timeUs, bytes, qpc, DiskRequestRing.TicksOf(elapsedMilliseconds, Stopwatch.Frequency)); // 요청 링 버퍼에는 반올림한 마이크로초가 아니라 전체 주파수의 틱으로 담음
    }

    /// 디스크 쓰기 완료: 읽기와 같이 잠금 없이 초별 집계만 갱신합니다 (요청 표에는 넣지 않음).
    internal void AddDiskWrite(int diskNumber, int pid, long bytes, double elapsedMilliseconds, DateTime time, long qpc = 0)
    {
        if (qpc == 0 || qpc <= Interlocked.Read(ref _observationEndTick))
        {
            _diskIo?.AddWrite(diskNumber, pid, bytes, ToMicroseconds(elapsedMilliseconds), SessionTimeUs(time), qpc, DiskRequestRing.TicksOf(elapsedMilliseconds, Stopwatch.Frequency));
        }
    }

    internal void AddDiskFlush(int diskNumber, DateTime time, long qpc)
    {
        if (qpc == 0 || qpc <= Interlocked.Read(ref _observationEndTick))
        {
            _diskIo?.AddFlush(diskNumber, SessionTimeUs(time));
        }
    }

    // 이벤트 헤더의 QPC 틱 (프레임 이벤트와 같은 틱이라 변환 없이 맞춤)
#pragma warning disable CS0618
    private static long QpcOf(Microsoft.Diagnostics.Tracing.TraceEvent data) => data.TimeStampQPC;
#pragma warning restore CS0618

    private void CloseRawWindow(DateTimeOffset atUtc)
    {
        if (_rawWindowStartedUs is not { } started)
        {
            return;
        }

        _rawWindows.Add(new IoSummaryWindow(started, Math.Max(started, SessionTimeUs(atUtc))));
        _rawWindowStartedUs = null;
    }

    private void AddPendingReadMode(ulong key, string? fallback, long bytes, uint flags)
    {
        var pendingKey = new PendingReadModeKey(key, fallback, flags);
        if (_pendingReadModes.TryGetValue(pendingKey, out PendingReadModeTotals totals))
        {
            totals.Requests++;
            totals.Bytes += Math.Max(0, bytes);
            _pendingReadModes[pendingKey] = totals;
            return;
        }

        if (_pendingReadModes.Count >= MaxPendingReadModeGroups)
        {
            _ioSummary!.AddProcessRead(null, 1, bytes, flags); // 이름 대기 표가 찼으면 더 저장하지 않고 미해결 읽기로 남김
            return;
        }

        _pendingReadModes.Add(pendingKey, new PendingReadModeTotals(1, Math.Max(0, bytes)));
    }

    private void FlushPendingReadModes()
    {
        if (_readModesFlushed || _ioSummary is null)
        {
            return;
        }

        foreach ((PendingReadModeKey key, PendingReadModeTotals totals) in _pendingReadModes)
        {
            string? name = _names.Settle(key.FileKey, key.Fallback);
            _ioSummary.AddProcessRead(name is null ? null : _devices.ToDosPath(name), totals.Requests, totals.Bytes, key.Flags);
        }

        _pendingReadModes.Clear();
        _readModesFlushed = true;
    }

    /// 관찰 시작을 0 으로 한 마이크로초. 관찰 시작보다 앞선 이벤트는 음수로 남겨 원시 0점과의 차이가 잘리지 않게 합니다 (시간 원점을 쓰는 쪽이 따로 0 으로 자름).
    private long SessionTimeUs(DateTimeOffset time) => (long)(time.ToUniversalTime() - _originUtc).TotalMicroseconds;

    private long SessionTimeUs(DateTime time) => SessionTimeUs(new DateTimeOffset(time));

    private static long ToMicroseconds(double milliseconds) =>
        double.IsFinite(milliseconds) && milliseconds > 0 && milliseconds < long.MaxValue / 1000d
            ? (long)Math.Round(milliseconds * 1000d, MidpointRounding.AwayFromZero)
            : 0;

    internal void AddWrite(DateTime time, int pid, ulong key, ulong fileObject, long offset = 0, long size = 0, uint ioFlags = 0)
    {
        // 원시 기록의 쓰기는 수집 구간 안만 봄: 예전 창마다 세션과 같은 범위라 가변 파일 판정이 달라지지 않고, 구간 밖에서 표가 자라지 않음. 입출력 요약의 쓰기 기록은 읽기 집계처럼 세션 전체를 봄
        if (_rawFrozen && _ioSummary is null)
        {
            return;
        }

        lock (_rawLock)
        {
            if ((_rawFrozen && _ioSummary is null) || !_tree.IsTarget(pid))
            {
                return;
            }

            (string? name, string? fallback) = _names.AtRead(key, fileObject);
            if (_ioSummary is not null && size > 0 && (name ?? fallback) is { } written)
            {
                _ioSummary.AddProcessWrite(_devices.ToDosPath(written), offset, size, ioFlags, SessionTimeUs(time)); // 쓴 위치·크기·캐시 없음 표시: 이름을 아직 모르는 쓰기는 모으지 않음
            }

            if (_rawFrozen || !_window.IsOpen || !_written.Add(key))
            {
                return;
            }

            if (name is null)
            {
                _pending.Add((_records.Count, key, fallback));
            }

            _records.Add(TraceRecord.Write(time, pid, name ?? ""));
        }
    }

    private static string FirstToken(string commandLine)
    {
        string s = commandLine.TrimStart();
        if (s.StartsWith('"'))
        {
            int close = s.IndexOf('"', 1);
            return close < 0 ? s[1..] : s[1..close];
        }

        int space = s.IndexOf(' ');
        return space < 0 ? s : s[..space];
    }

    private readonly record struct PendingReadModeKey(ulong FileKey, string? Fallback, uint Flags);

    private record struct PendingReadModeTotals(long Requests, long Bytes);
}
