using AsterCache.Core.Logging;
using AsterCache.Core.Trace;
using AsterCache.Windows;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;

namespace AsterCache.Tracer;

/// 관리자 전용 실시간 커널 ETW 세션. 원시 모드는 Process + FileIO + FileIOInit, 디스크 진단 모드는 Process + DiskIO 만 요청합니다.
///
/// 세션 이름: TraceEvent 문서 (TraceEventSession.EnableKernelProvider) 는 "Windows 8 전에는 세션 이름이 NT Kernel Logger 여야 한다" 고 적습니다.
/// NT Kernel Logger 는 시스템에 하나뿐이라 wpr·xperf·Procmon 등과 겹치면 서로를 끕니다. Windows 8 이상에서는 다른 이름의 세션에서도
/// 커널 이벤트를 켤 수 있으므로 (시스템 로거 세션, 최대 8개) 기본 이름은 고유한 <see cref="DefaultSessionName"/> 입니다.
/// 같은 이름의 세션이 이미 있으면 기본은 실패합니다 (NoRestartOnCreate: 남의 세션을 끄지 않음). 이전 실행이 남긴 고아 세션이면
/// restartExisting 으로 다시 만듭니다.
///
/// 버퍼: <see cref="DefaultBufferMB"/> (64 MB, TraceEvent 기본과 같음). 예전 256 MB 는 세션 메모리 비용이 커서 되돌렸습니다.
/// 그 크기로 세션을 못 열면 <see cref="FallbackBufferMB"/> 로 한 번 다시 시도합니다. 유실 수는 <see cref="EventsLost"/> 로 남깁니다.
///
/// 알려진 한계: 세션을 켠 뒤 처리 스레드가 붙기까지의 짧은 틈은 실제 실행으로 확인이 필요합니다. 이름을 못 푼 읽기는 <see cref="Unresolved"/> 로 셉니다.
/// 세션 시작 전에 열린 파일의 읽기는 이름을 풀지 못해 버려집니다 (실제 실행으로 확인: 세션 정지 때 정리 이벤트도 오지 않음).
/// 그래서 서비스는 창마다 새 세션을 열지 않고 첫 세션을 게임 끝까지 두며 <see cref="PauseWindow"/> / <see cref="ResumeWindow"/> 로 읽기 수집 구간만 여닫습니다.
public sealed class LiveSession : IDisposable
{
    public const string DefaultSessionName = "AsterCacheTrace";

    /// 세션 버퍼 총량 (MB). 256 MB 는 세션 메모리 비용이 커서 TraceEvent 기본 64 MB 로 되돌림 (유실 수는 EventsLost 로 기록).
    public const int DefaultBufferMB = 64;

    /// Stop 이 처리 스레드를 기다리는 상한. 넘으면 추적 기록을 버리고 TraceIncompleteException 으로 실패합니다 (멈춘 처리 스레드가 서비스 종료를 붙잡지 않게).
    public static readonly TimeSpan PumpWaitLimit = TimeSpan.FromSeconds(10);

    /// DefaultBufferMB 로 세션을 열지 못할 때 쓰는 TraceEvent 기본 크기.
    public const int FallbackBufferMB = 64;

    /// 원시 추적 기록 없이 디스크 완료만 모을 때 요청하는 버퍼 크기.
    public const int DiskReadLogBufferMB = 16;

    /// 디스크 완료와 함께 파일 수준 이벤트 (열기·읽기·닫기) 를 플레이 전체에 대해 모을 때 요청하는 버퍼 크기 (원시 추적 모드와 같음: 시스템 전체의 파일 이벤트가 같이 오므로).
    public const int FileEventLogBufferMB = 64;

    /// 디스크 진단 모드는 게임 중 플러시 비용을 낮추기 위해 1초마다 내립니다.
    public static readonly TimeSpan DiskReadLogFlushInterval = TimeSpan.FromSeconds(1);

    /// 비정상 종료 뒤 남은 자동 추적 세션이 있으면 끕니다.
    public static bool StopStale(string sessionName)
    {
        using TraceEventSession? stale = TraceEventSession.GetActiveSession(sessionName);
        if (stale is null)
        {
            return false;
        }

        stale.Stop();
        return true;
    }

    private readonly TraceEventSession _session;
    private readonly KernelCollector _collector;
    private readonly Task _pump;
    private readonly Timer? _flusher;
    private readonly ILog? _log;
    private readonly DiskRequestRing? _requestRing;
    private int _stopRequested;
    private int _disposeRequested;
    private int _sessionDisposed;
    private DateTimeOffset? _stoppedAtUtc; // ETW 세션을 멈춘 시각: 초별 쓰기 집계의 관찰 끝 (그 뒤 처리 스레드가 끝나기까지는 관찰이 아님)
    private int _pumpWaitTimedOut; // Stop 이 처리 스레드를 limit 만큼 기다리고도 못 끝냈음: Dispose 가 같은 시간을 또 기다리지 않고 바로 지연 해제로 넘김

    private LiveSession(TraceEventSession session, KernelCollector collector, Task pump, Timer? flusher, ILog? log, DiskRequestRing? requestRing)
    {
        _requestRing = requestRing;
        _session = session;
        _collector = collector;
        _pump = pump;
        _flusher = flusher;
        _log = log;
    }

    /// 대상 프로세스 트리가 지금 하나라도 살아 있는가 / 세션이 한 번이라도 본 적이 있는가.
    public bool TargetsActive => _collector.TargetsActive;

    public bool SawTarget => _collector.SawTarget;

    public int Unresolved => _collector.Unresolved;

    /// 읽기 이름 해석 집계 (Stop 뒤에 읽음; 리스너 없이 시작했으면 Resolved·Late 는 0).
    public ReadNameStats NameStats => new(_collector.ResolvedReads, _collector.LateReads, _collector.Unresolved);

    /// 세션이 버퍼 부족으로 잃은 이벤트 수 (Stop 직전 값). 0 이 아니면 이 기록은 불완전합니다.
    public long EventsLost { get; private set; }

    /// 디스크 읽기 요청 표와 총계 (Stop 뒤에 읽음, 집계를 켜지 않았으면 null). 파일·블록으로의 변환은 끝난 뒤 IoLayoutScan 이 합니다.
    public IoRequestSnapshot? IoRequests { get; private set; }

    /// 개별 디스크 읽기 완료 (Stop 뒤에 읽음, 집계를 켜지 않았으면 null).
    public PerReadDiskReadSnapshot? PerReadDiskReads { get; private set; }

    /// 파일 수준 이벤트 (열기·읽기 요청과 완료·닫기, Stop 뒤에 읽음, 켜지 않았으면 null).
    public FileEventSnapshot? FileEvents { get; private set; }

    /// 이 세션이 이벤트를 잃은 초와 그 초의 증가분 (1 초 주기 타이머가 읽은 값: 주기를 켠 세션만 채워짐).
    public IReadOnlyDictionary<long, long> LostSeconds => _collector.LostSeconds.BySecond;

    /// 비관리자면 NotAdminException (세션을 만들기 전에 검사).
    public static LiveSession Start(IReadOnlyCollection<string> exeNames, string sessionName = DefaultSessionName, bool restartExisting = false,
        Func<bool>? isAdmin = null, DevicePaths? devices = null, int bufferMB = DefaultBufferMB, LiveListener? listener = null,
        TimeSpan? flushInterval = null, ILog? log = null, IReadOnlyCollection<string>? ioSummaryRoots = null, DiskRequestRing? requestRing = null,
        bool diskReadLogOnly = false, string? perReadSpillPath = null, string? fileEventSpillPath = null)
    {
        Elevation.RequireAdmin(isAdmin);
        try
        {
            return Open(exeNames, sessionName, restartExisting, devices, bufferMB, listener, flushInterval, log, ioSummaryRoots, requestRing, diskReadLogOnly, perReadSpillPath, fileEventSpillPath);
        }
        catch (Exception) when (bufferMB > FallbackBufferMB)
        {
            return Open(exeNames, sessionName, restartExisting, devices, FallbackBufferMB, listener, flushInterval, log, ioSummaryRoots, requestRing, diskReadLogOnly, perReadSpillPath, fileEventSpillPath);
        }
    }

    private static LiveSession Open(
        IReadOnlyCollection<string> exeNames, string sessionName, bool restartExisting, DevicePaths? devices, int bufferMB, LiveListener? listener,
        TimeSpan? flushInterval, ILog? log, IReadOnlyCollection<string>? ioSummaryRoots, DiskRequestRing? requestRing, bool diskReadLogOnly, string? perReadSpillPath, string? fileEventSpillPath)
    {
        IReadOnlySet<uint>? gameDisks = ioSummaryRoots is { Count: > 0 } ? GameDiskNumbers(ioSummaryRoots) : null; // 세션을 열기 전에 한 번만 조회
        if (diskReadLogOnly && gameDisks is null)
        {
            throw new InvalidOperationException("the game's physical disk could not be resolved");
        }
        var session = new TraceEventSession(sessionName,
            restartExisting ? TraceEventSessionOptions.Create : TraceEventSessionOptions.NoRestartOnCreate);
        try
        {
            session.BufferSizeMB = bufferMB; // 제공자를 켜기 전에만 설정 가능
            KernelTraceEventParser.Keywords keywords = diskReadLogOnly
                ? KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.DiskIO
                : KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit;
            if (diskReadLogOnly && fileEventSpillPath is not null)
            {
                keywords |= KernelTraceEventParser.Keywords.FileIO | KernelTraceEventParser.Keywords.FileIOInit; // 파일 열기·읽기 요청 (Init) 과 완료·이름 (FileIO)
            }
            if (!diskReadLogOnly && ioSummaryRoots is { Count: > 0 })
            {
                keywords |= KernelTraceEventParser.Keywords.DiskIO; // 디스크 읽기 완료만: 위치·크기·지연이 오고, 파일은 끝난 뒤 배치로 정함
            }

            session.EnableKernelProvider(keywords);
            IoSummaryCollector? ioSummary = ioSummaryRoots is { Count: > 0 }
                ? new IoSummaryCollector(DateTimeOffset.UtcNow, gameDisks, maxRequests: diskReadLogOnly ? 0 : IoSummaryCollector.MaxRequests,
                    readModeRoots: diskReadLogOnly ? null : ioSummaryRoots, observeSelfReads: !diskReadLogOnly)
                : null;
            var collector = new KernelCollector(session.Source.Kernel, exeNames, devices ?? DevicePaths.FromSystem(), listener, ioSummary, requestRing,
                PerReadBufferBudget.Shared, recordRaw: !diskReadLogOnly, trackFiles: !diskReadLogOnly, perReadSpillPath: perReadSpillPath, fileEventSpillPath: fileEventSpillPath);
            Task pump = Task.Run(() => session.Source.Process());
            // 실시간 알림을 받는 쪽은 버퍼가 차기를 기다리지 않도록 짧은 간격으로 내려 보냄 (SessionFlush). 같은 주기에 세션이 잃은 이벤트 수도 읽어 유실이 생긴 초를 남김.
            Timer? flusher = flushInterval is { } every ? new Timer(_ =>
            {
                SessionFlush.Flush(sessionName);
                NoteLost(session, collector);
            }, null, every, every) : null;
            return new LiveSession(session, collector, pump, flusher, log, requestRing);
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private static void NoteLost(TraceEventSession session, KernelCollector collector)
    {
        try
        {
            collector.NoteEventsLost(session.EventsLost);
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            // 세션이 이미 멈춰 유실 수를 못 읽으면 직전 값 유지
        }
    }

    private static IReadOnlySet<uint>? GameDiskNumbers(IEnumerable<string> roots)
    {
        var numbers = new HashSet<uint>();
        foreach (string root in roots)
        {
            if (VolumeDisks.DiskNumbers(root) is not { Count: > 0 } disks)
            {
                return null;
            }

            numbers.UnionWith(disks);
        }

        return numbers.Count > 0 ? numbers : null;
    }

    /// 읽기 수집 구간을 닫습니다: 세션과 파일 이름표는 게임 끝까지 두고 읽기 이벤트만 버립니다 (구간 밖에서 열린 파일의 이름을 잃지 않게).
    /// 실시간 알림과 그 내려보내기 타이머도 이때 뗍니다. 닫기 전 구간의 집계를 돌려줍니다.
    /// 처리 스레드가 이미 끝났으면 TraceIncompleteException (남은 구간이 조용히 0건이 되지 않게).
    public WindowStats PauseWindow()
    {
        ThrowIfPumpEnded();
        _flusher?.Dispose();
        _collector.Pause();
        return _collector.TakeWindowStats() with { EventsLost = _session.EventsLost };
    }

    /// 닫아 둔 수집 구간을 다시 엽니다. 처리 스레드가 이미 끝났으면 TraceIncompleteException.
    public void ResumeWindow()
    {
        ThrowIfPumpEnded();
        _collector.Resume();
    }

    public void NoteTriggerStart() => _collector.NoteTriggerStart();

    public void StopObservationAt(DateTimeOffset endedAtUtc, long endedAtTick, string reason) =>
        _collector.StopObservationAt(endedAtUtc, endedAtTick, reason);

    public void FreezeRawRecords()
    {
        ThrowIfPumpEnded();
        _collector.FreezeRawRecords();
    }

    private void ThrowIfPumpEnded()
    {
        if (_pump.IsCompleted)
        {
            throw new TraceIncompleteException("trace pump ended before the session was stopped");
        }
    }

    /// 이름 표 크기와 모은 기록 수 (Stop 뒤에 읽음).
    public (int Names, int Records) Footprint => _collector.Footprint;

    /// 세션을 멈추고 남은 이벤트까지 처리한 뒤 모은 기록을 돌려줍니다.
    public List<TraceRecord> Stop()
    {
        RequestStop();
        try
        {
            List<TraceRecord> records = FinishAfterPump(_pump, PumpWaitLimit, _collector.Finish, _log);
            DateTimeOffset endedAtUtc = DateTimeOffset.UtcNow;
            IoRequests = _collector.FinishIoRequests(endedAtUtc, EventsLost, _stoppedAtUtc);
            PerReadDiskReads = _collector.FinishPerReadDiskReads(_stoppedAtUtc ?? endedAtUtc);
            FileEvents = _collector.FinishFileEvents();
            _collector.NoteEventsLost(EventsLost); // 정지 직전 값으로 마지막 증가분을 남김
            return records;
        }
        catch (TraceIncompleteException)
        {
            Volatile.Write(ref _pumpWaitTimedOut, 1);
            throw;
        }
    }

    private void RequestStop()
    {
        if (StopOnce(ref _stopRequested, () =>
        {
            _flusher?.Dispose();
            return _session.EventsLost;
        }, () =>
        {
            _session.Stop();
            _stoppedAtUtc = DateTimeOffset.UtcNow;
        }) is { } eventsLost)
        {
            EventsLost = eventsLost;
        }
    }

    /// 정지는 한 번만: Stop·Dispose·취소·예외 경로가 겹쳐 불려도 이미 멈췄거나 멈추다 실패했으면 (WMI 0x80071069 와 같은 이미 없는 세션 조회) 다시 부르지 않고 null.
    internal static long? StopOnce(ref int requested, Func<long> readEventsLost, Action stop) =>
        Interlocked.Exchange(ref requested, 1) != 0 ? null : StopSession(readEventsLost, stop);

    internal static long StopSession(Func<long> readEventsLost, Action stop)
    {
        long eventsLost = readEventsLost();
        stop();
        return eventsLost;
    }

    /// 처리 스레드가 끝났음이 확인된 뒤에만 수집기를 정리합니다. 시간 초과면 이벤트 콜백이 아직 수집기를 고치고 있을 수 있어 (같은 목록을 동시에 건드림)
    /// 결과를 버리고 불완전 추적 기록으로 실패시킵니다.
    internal static List<TraceRecord> FinishAfterPump(Task pump, TimeSpan limit, Func<List<TraceRecord>> finish, ILog? log)
    {
        if (!WaitPump(pump, limit))
        {
            log?.Error($"trace pump did not stop within {limit.TotalSeconds:0} s; trace discarded as incomplete");
            throw new TraceIncompleteException($"trace pump did not stop within {limit.TotalSeconds:0} s");
        }

        return finish();
    }

    /// 처리 스레드가 limit 안에 끝나면 true, 넘으면 false (그 뒤로는 기다리지 않음).
    internal static bool WaitPump(Task pump, TimeSpan limit) => pump.Wait(limit);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeRequested, 1) != 0)
        {
            return;
        }

        if (PerReadDiskReads is null)
        {
            _collector.ReleasePerReadBuffer(); // 스냅샷을 내주지 못한 채 정리되면 예산을 바로 돌려줌 (내준 쪽은 쓰기를 마친 뒤 직접 돌려줌)
        }

        _requestRing?.Close(System.Diagnostics.Stopwatch.GetTimestamp()); // 정상 종료 (Stop) 에서 이미 닫았으면 그 시각이 남음: 비정상 종료에서도 관찰이 끝났음을 알림
        DisposeAfterStop(_pump, PumpWaitLimit, RequestStop, DisposeSession, _log, Volatile.Read(ref _pumpWaitTimedOut) != 0);
    }

    private void DisposeSession()
    {
        if (Interlocked.Exchange(ref _sessionDisposed, 1) == 0)
        {
            _session.Dispose();
        }
    }

    internal static void DisposeAfterStop(Task pump, TimeSpan limit, Action requestStop, Action disposeSession, ILog? log, bool alreadyWaited = false)
    {
        try
        {
            requestStop();
        }
        catch (Exception e)
        {
            log?.Warn($"trace session stop failed ({e.GetType().Name}); session cleanup will wait for the pump");
        }

        bool stopped;
        try
        {
            stopped = alreadyWaited ? pump.IsCompleted : pump.Wait(limit); // 앞선 Stop 의 대기가 시간 초과였으면 다시 기다리지 않음
        }
        catch (AggregateException)
        {
            stopped = true; // 실패한 처리 작업도 세션에 더는 접근하지 않습니다.
        }

        if (stopped)
        {
            disposeSession();
            return;
        }

        log?.Warn($"trace pump still running after {limit.TotalSeconds:0} s; session disposal deferred until it ends");
        _ = pump.ContinueWith(_ => disposeSession(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

/// 추적 처리 스레드가 제때 끝나지 않아 기록이 불완전함.
public sealed class TraceIncompleteException(string message) : InvalidOperationException(message);
