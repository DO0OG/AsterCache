using System.Diagnostics;
using System.Globalization;
using AsterCache.Core.Logging;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Prefetch;

namespace AsterCache.Service;

/// 시작 스트림과 구간별 집합 경로가 같이 쓰는 스트림 본체 (RunStream): 읽기 카운터 표본·경계·상한·양보 판정과 묶음별 메모리 게이트. 디스패처가 직렬이라 모두 Handle 스레드에서 돕니다.
public sealed partial class GameDispatcher
{
    private StreamHeadroom? _headroom; // 메모리 여유 조회 (스트림은 디스패처 스레드에서 차례로 돎)

    /// 스트림이 낸 묶음의 요청·받아들인 바이트를 세고 (초 단위 기록의 service_stream_* 열), 끝날 때 그 구간의 디스크 표본을 한 줄로 남기는 판정판 (플레이 기록과 같은 것, 없으면 아무것도 하지 않음). 스트림의 동작에는 쓰지 않습니다.
    internal LoadPhaseBoard? LoadPhases { get; set; }

    /// 스트림 한 번의 구성. Ops 가 null 이면 시작 목록 전체 (IGameStreamer.StreamCoordinated).
    private sealed record StreamSpec(IReadOnlyList<ReadOp>? Ops, bool StartLow, bool MemoryGate, bool IgnoreBoundary = false, bool YieldToQueuedGame = false, ServiceReadPath ReadPath = ServiceReadPath.StartStream,
        bool PhaseBudget = false, bool BulkStop = false, int? CapSeconds = null, IReadOnlyList<(int Pid, long ReadBytes, long WorkingSetBytes)>? Baseline = null, double ResidentShare = 0, double? MaxWsMib = null, Func<bool>? PhaseOver = null);

    private const string PhaseUsageUnavailable = "phase usage unavailable";

    private sealed record StreamOutcome(StreamStats Stats, double Seconds, double MbPerSecond, bool BoundaryStopped, bool CapStopped, string? OtherStop, bool Cancelled,
        double YieldedSeconds, RuntimeLoadBoundary Boundary, bool BulkStopped = false, double BulkAtSeconds = 0);

    // 대기열 어디에든 다른 게임의 시작이 있는가 (그 시작을 먼저 처리하려고 긴 목록 스트림을 끝냄)
    private bool OtherGameQueued(GameSettings g) => _env.OtherGameQueued(g.Name);

    private static string MiB(long bytes) => (bytes / 1_048_576d).ToString("F0", CultureInfo.CurrentCulture);

    // 시작 스트림: 시작 목록 전체를 흘립니다.
    private bool StreamFirst(GameSettings g, ProcessStart start, DiskReadCoordinator.Lease? lease, CancellationToken stop)
    {
        StreamOutcome o = RunStream(g, lease, stop, new StreamSpec(null, false, false));
        double mbPerSecond = o.MbPerSecond;
        if (o.BoundaryStopped)
        {
            _log.Info($"{g.Name}: start stream stopped at load boundary after {o.Stats.Bytes} bytes, {o.Seconds:F1} s ({mbPerSecond:F1} MB/s); boundary at {o.Boundary.BoundaryMs} ms, peak {o.Boundary.PeakBytes >> 20} MiB per 10 s, last window {o.Boundary.LastWindowBytes >> 20} MiB, observed {o.Boundary.ObservedMs / 1000d:F1} s");
            ReportStream(start, "stopped", "load boundary", o.Stats.Bytes, o.Seconds, mbPerSecond);
            return false;
        }

        if (o.CapStopped)
        {
            _log.Info($"{g.Name}: start stream stopped at cap after {o.Stats.Bytes} bytes, {o.Seconds:F1} s ({mbPerSecond:F1} MB/s)");
            ReportStream(start, "stopped", "cap", o.Stats.Bytes, o.Seconds, mbPerSecond);
            return false;
        }

        if (o.OtherStop is not null)
        {
            _log.Info($"{g.Name}: start stream stopped at {o.OtherStop} after {o.Stats.Bytes} bytes, {o.Seconds:F1} s ({mbPerSecond:F1} MB/s)");
            ReportStream(start, "stopped", o.OtherStop, o.Stats.Bytes, o.Seconds, mbPerSecond);
            return false;
        }

        if (o.Cancelled)
        {
            _log.Info($"{g.Name}: start stream cancelled after {o.Stats.Bytes} bytes");
            ReportStream(start, "cancelled", "cancelled", o.Stats.Bytes, o.Seconds, mbPerSecond);
            return false;
        }

        _log.Info($"{g.Name}: streamed {o.Stats.Bytes} bytes in {o.Stats.Requests} requests, {o.Stats.Errors} errors, {o.Seconds:F3} s ({mbPerSecond:F1} MB/s)");
        ReportStream(start, "completed", null, o.Stats.Bytes, o.Seconds, mbPerSecond);
        return true;
    }

    // 스트림 종료 때의 한 줄: 낸 묶음 수, 요청·받아들인 바이트, 걸린 시간, 낮은 I/O 우선순위로 보낸 시간, 그 구간에 게임 드라이브에 대기열이 있던 표본의 비율과 읽기 한 번의 평균 지연 (플레이 기록이 이미 1초마다 읽은 디스크 값의 집계),
    // 메모리 여유가 돌아올 때까지 기다린 묶음 수와 그 시간, 스트림 동안의 최소 여유 (조회한 적이 없으면 none).
    internal static string StreamReadsLine(string game, ServiceReadPath path, long batches, long requested, long accepted, long sparseBuffered, double seconds, double lowSeconds, DiskTally disk, StreamHeadroom? headroom = null) =>
        FormattableString.Invariant($"{game}: {(path == ServiceReadPath.StageStream ? "stage" : "start")} stream reads: {batches} batches, requested {requested / 1_048_576d:F1} MiB, accepted {accepted / 1_048_576d:F1} MiB, sparse buffered {sparseBuffered / 1_048_576d:F1} MiB in {seconds:F1} s, low I/O priority {lowSeconds:F1} s; {disk.Text()}; memory headroom held {headroom?.HeldBatches ?? 0} batches {headroom?.HeldSeconds ?? 0:F1} s, min {(headroom?.MinBytes is { } min ? $"{min / 1_048_576d:F0} MiB" : "none")}");

    // 시작 스트림·구간별 집합 스트림 공통 본체: 읽기 카운터를 1 초마다 표본해 경계·상한·양보를 판정하고, 묶음마다 메모리 게이트와 우선순위를 적용합니다.
    private StreamOutcome RunStream(GameSettings g, DiskReadCoordinator.Lease? lease, CancellationToken stop, StreamSpec spec)
    {
        using var activity = ServiceActivity.Begin(ServiceOp.Stream); // 초 단위 기록의 동작 표시
        CancellationToken streamStop = lease?.Token ?? stop;
        int capSeconds = Math.Max(0, spec.CapSeconds ?? _env.StartStreamCapSeconds());
        long startedAt = _env.Timestamp();
        long lastSampleAt = spec.PhaseBudget ? startedAt - (2 * Stopwatch.Frequency) : startedAt; // 구간 읽기는 첫 확인에서 바로 표본 (알아챈 뒤 흐른 시간의 읽기를 놓치지 않음)
        long phaseWorkingSet = 0; // 구간 읽기: 마지막 조회의 게임 작업 집합 (바이트)
        long phaseBase = 0;
        long processReadBytes = 0;
        var previousReads = new Dictionary<int, long>();
        var boundary = new RuntimeLoadBoundary();
        int boundaryStopped = 0;
        int bulkStopped = 0;
        double bulkAt = 0;
        var bulkWindow = new Queue<(long Timestamp, long Bytes)>(); // 큰 읽기 시작 판정: 최근 5초의 게임 읽기 전송
        int capStopped = 0;
        string? otherStop = null;
        int wantLow = spec.StartLow ? 1 : 0;
        bool low = spec.StartLow;
        DateTimeOffset? quietSince = null;
        IReadOnlyList<ReadOp>? streamOps = spec.Ops is null ? null : StageStreamPlans.Split(spec.Ops); // 한 묶음이 64 MiB 를 크게 넘지 않게 잘라, 우선순위 전환과 메모리 게이트가 묶음마다 듣게 함
        long remainingBytes = streamOps is null ? long.MaxValue : streamOps.Sum(o => o.Length);
        ReadYield? readYield = spec.StartLow ? new ReadYield(_env.SetReadIoLow, true) : null;
        object sampleLock = new();
        ServiceReadCounts? counts = LoadPhases?.ServiceReads.CountsOf(g.Name); // 시작 때 한 번 얻음: 묶음·조각마다는 원자적 더하기만
        DiskTally tallyBefore = LoadPhases?.TallyOf(g.Name) ?? default;
        long batches = 0;
        long requestedBytes = 0;
        long acceptedBytes = 0;
        long sparseBytes = 0;
        long fragmentBase = 0; // 지금 조각 호출에서 앞 조각까지 받아들여진 바이트
        StreamHeadroom headroom = _headroom ??= new StreamHeadroom(_env.Lists, _env.Timestamp); // 조회 주기를 스트림 사이에도 공유
        headroom.BeginStream();
        bool lookupFailedLogged = false;
        using var issueStop = CancellationTokenSource.CreateLinkedTokenSource(streamStop);

        IReadOnlyList<(int Pid, string Exe, long ReadBytes)> Counters()
        {
            if (spec.PhaseBudget)
            {
                // 프로세스를 열지 않는 시스템 조회만 씀 (없으면 이 경로는 그 게임에서 쓰지 않음)
                IReadOnlyList<(int Pid, long ReadBytes, long WorkingSetBytes)> usage = _env.PhaseUsage(g.ExeNames) ?? throw new InvalidOperationException(PhaseUsageUnavailable);
                Interlocked.Exchange(ref phaseWorkingSet, usage.Sum(u => u.WorkingSetBytes));
                return [.. usage.Select(u => (u.Pid, string.Empty, u.ReadBytes))];
            }

            return [.. _env.ReadCounters(g.ExeNames).Select(c => (c.Pid, string.Empty, c.ReadBytes))];
        }

        void StopFor(string reason)
        {
            _ = Interlocked.CompareExchange(ref otherStop, reason, null);
        }

        try
        {
            foreach ((int pid, _, long bytes) in spec.Baseline is { } known ? known.Select(u => (u.Pid, string.Empty, u.ReadBytes)) : Counters())
            {
                previousReads[pid] = bytes; // 구간 읽기의 기준은 실행 파일을 알아챈 시각의 값 (계획·표본 사이에 시작된 게임 읽기를 놓치지 않음)
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            _log.Warn($"{g.Name}: start stream read counters unavailable ({e.GetType().Name})");
        }

        _ = boundary.Update(0, 0);

        void SampleReadCounters()
        {
            bool shouldCancel = false;
            bool sampleFailed = false;
            lock (sampleLock)
            {
                if (issueStop.IsCancellationRequested)
                {
                    return;
                }

                long timestamp = _env.Timestamp();
                TimeSpan elapsed = Stopwatch.GetElapsedTime(startedAt, timestamp);
                if (capSeconds > 0 && elapsed >= TimeSpan.FromSeconds(capSeconds))
                {
                    Volatile.Write(ref capStopped, 1);
                    shouldCancel = true;
                }
                else if (Stopwatch.GetElapsedTime(lastSampleAt, timestamp) >= TimeSpan.FromSeconds(1))
                {
                    try
                    {
                        long gameDelta = 0;
                        IReadOnlyList<(int Pid, string Exe, long ReadBytes)> counters = Counters();
                        if (spec.PhaseBudget && counters.Count == 0)
                        {
                            StopFor("game exited");
                            shouldCancel = true;
                        }

                        foreach ((int pid, _, long bytes) in counters)
                        {
                            long delta = previousReads.TryGetValue(pid, out long previous) ? (bytes >= previous ? bytes - previous : bytes) : bytes;
                            gameDelta = checked(gameDelta + Math.Max(0, delta));
                            processReadBytes = checked(processReadBytes + Math.Max(0, delta));

                            previousReads[pid] = bytes;
                        }

                        if (spec.BulkStop)
                        {
                            bulkWindow.Enqueue((timestamp, Math.Max(0, gameDelta)));
                            while (bulkWindow.Count > 0 && Stopwatch.GetElapsedTime(bulkWindow.Peek().Timestamp, timestamp) > TimeSpan.FromSeconds(LoadPhaseRules.BulkWindowSeconds))
                            {
                                _ = bulkWindow.Dequeue();
                            }

                            if (bulkWindow.Sum(w => w.Bytes) >= LoadPhaseRules.BulkBytes && Interlocked.CompareExchange(ref bulkStopped, 1, 0) == 0)
                            {
                                bulkAt = elapsed.TotalSeconds;
                                shouldCancel = true;
                            }
                        }

                        if (boundary.Update((long)elapsed.TotalMilliseconds, processReadBytes) && !spec.IgnoreBoundary) // 로드 구간 목록은 첫 휴지에서 멈추지 않음 (목록 끝·시간 상한에서 멈춤)
                        {
                            Volatile.Write(ref boundaryStopped, 1);
                            shouldCancel = true;
                        }

                        if (readYield is not null)
                        {
                            (low, quietSince) = StageStreamRule.NextPriority(low, quietSince, StageStreamRule.WantLow(gameDelta, Stopwatch.GetElapsedTime(lastSampleAt, timestamp).TotalSeconds), _now());
                            Volatile.Write(ref wantLow, low ? 1 : 0);
                        }
                    }
                    catch (InvalidOperationException e) when (spec.PhaseBudget && e.Message == PhaseUsageUnavailable)
                    {
                        StopFor("read counters unavailable");
                        shouldCancel = true;
                    }
                    catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
                    {
                        sampleFailed = true;
                    }

                    lastSampleAt = timestamp;
                }
            }

            if (sampleFailed)
            {
                _log.Warn($"{g.Name}: start stream read counter sample failed");
            }

            if (shouldCancel)
            {
                issueStop.Cancel();
            }
        }

        async Task SampleLoop(CancellationToken token)
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                SampleReadCounters();
            }
        }

        bool LeaseValid() => !issueStop.IsCancellationRequested && (lease?.IsValid ?? !stop.IsCancellationRequested);

        bool MemoryShort()
        {
            if (!spec.MemoryGate)
            {
                return false;
            }

            try
            {
                if (spec.PhaseBudget)
                {
                    // 구간 읽기의 예산식: 이 구간에 낸 누계 + 다음 묶음 ≤ min(상한, 가용 - 게임이 더 가져갈 양 - 1,024 MiB)
                    double ram = _env.PhysicalRamMib();
                    double growth = spec.MaxWsMib is { } maxWs ? LoadPhaseBudget.GameGrowthMib([maxWs], Interlocked.Read(ref phaseWorkingSet) / 1048576d, ram) : LoadPhaseBudget.GameGrowthMib([], 0, ram); // 이 열쇠의 지난 구간들이 쓴 작업 집합 최댓값 (없으면 물리 메모리의 40%)
                    double limit = LoadPhaseBudget.LimitMib(_env.AvailableMib(), growth, LoadPhaseRules.CapBlocks(ram) * 64d / 1024);
                    if (!LoadPhaseBudget.CanRead(Interlocked.Read(ref requestedBytes) / 1048576d, Math.Min(StageStreamPlans.GateBatchBytes, Interlocked.Read(ref remainingBytes)) / 1048576d, limit))
                    {
                        StopFor("memory budget");
                        return true;
                    }
                }

                if (!StageStreamRule.MemoryStop(_env.AvailableMib(), StageStreamRule.ReserveMib(g), Math.Min(StageStreamPlans.GateBatchBytes, Interlocked.Read(ref remainingBytes))))
                {
                    return false;
                }
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                return false; // 가용 메모리를 읽지 못하면 게이트 없음 (예열의 다른 경로와 같음)
            }

            StopFor("memory reserve");
            return true;
        }

        bool CanIssue()
        {
            if (issueStop.IsCancellationRequested || !(lease?.IsValid ?? !stop.IsCancellationRequested))
            {
                return false;
            }

            SampleReadCounters();
            if (!LeaseValid() || MemoryShort())
            {
                return false;
            }

            if (spec.PhaseOver?.Invoke() == true)
            {
                StopFor("left loading"); // 로딩 밖에서는 읽지 않음
                return false;
            }

            if (spec.YieldToQueuedGame && OtherGameQueued(g)) // 긴 목록이 디스패처를 붙잡고 다른 게임의 시작을 막지 않게
            {
                StopFor("another game started");
                return false;
            }

            _ = readYield?.Apply(Volatile.Read(ref wantLow) != 0, _now()); // 읽는 스레드에서만 부름
            return true;
        }

        // 크기가 bytes 인 다음 묶음이 메모리에 있는 페이지를 밀어내지 않고 들어올 여유가 없는가 (조회 실패도 여유 없음). 로그는 스트림 하나에 한 번.
        bool HeadroomShort(long bytes)
        {
            bool held = headroom.Short(bytes);
            if (held && headroom.LookupFailed && !lookupFailedLogged)
            {
                lookupFailedLogged = true;
                _log.Warn($"{g.Name}: {(spec.ReadPath == ServiceReadPath.StageStream ? "stage" : "start")} stream memory lists unavailable, no batch is issued until they can be read");
            }

            return held;
        }

        // 크기가 bytes 인 묶음을 내기 직전의 판정 (CanIssue 를 포함): 메모리 여유가 모자라면 그 묶음은 내지 않고 1 초마다 (표본 주기) 다시 보며,
        // 시간 상한·로딩 경계·양보로 끝날 때까지 기다립니다. 더 낼 묶음이 없는 종료 확인은 CanIssue 만 부르므로 기다리지 않습니다.
        bool Admit(long bytes)
        {
            long heldAt = 0;
            bool held = false;
            try
            {
                while (true)
                {
                    if (!CanIssue())
                    {
                        return false;
                    }

                    if (!HeadroomShort(bytes))
                    {
                        headroom.NoteIssued(bytes); // 같은 조회 결과를 잇단 묶음이 거듭 쓰지 않게
                        return true;
                    }

                    if (!held)
                    {
                        (held, heldAt) = (true, _env.Timestamp());
                    }

                    _env.Sleep(TimeSpan.FromSeconds(1), issueStop.Token);
                }
            }
            finally
            {
                if (held)
                {
                    headroom.NoteHeld(Stopwatch.GetElapsedTime(heldAt, _env.Timestamp()).TotalSeconds);
                }
            }
        }

        void Noted(string stage, long bytes, bool isData)
        {
            lease?.NoteReadIssue(stage, bytes, isData);
            if (spec.PhaseBudget && ZoneStreamer.TryFragmentProgress(stage, out bool phaseDone, out long phaseProgress))
            {
                // 로딩 판정에서 빼는 것은 실제로 디스크에서 읽은 양만 (받아들인 양 가운데 메모리에 없던 몫의 어림), 그 읽기가 일어난 표본에: 캐시 적중분은 빼지 않음. 기록기가 있을 때만 판정 입력이 있음
                if (phaseDone && phaseProgress > phaseBase)
                {
                    LoadPhases?.ServiceReads.Add(g.OriginRoot, (long)((phaseProgress - phaseBase) * (1 - spec.ResidentShare)), g.Name, spec.ReadPath);
                }

                phaseBase = phaseProgress;
            }

            if (counts is null)
            {
                return;
            }

            if (stage == PrefetchStreamer.BatchStage)
            {
                _ = Interlocked.Increment(ref batches); // 요청은 묶음을 내는 때에 셈
                _ = Interlocked.Add(ref requestedBytes, bytes);
                counts.AddStream(spec.ReadPath, bytes, 0);
            }
            else if (stage == ZoneStreamer.SparseBufferedStage)
            {
                _ = Interlocked.Add(ref sparseBytes, bytes); // 스파스 파일의 버퍼드 읽기는 선읽기가 받아들인 양이 아니라 디스크에서 읽은 것으로 셈
                counts.AddDisk(spec.ReadPath, bytes);
            }
            else if (ZoneStreamer.TryFragmentProgress(stage, out bool completed, out long progress))
            {
                if (completed && progress > fragmentBase)
                {
                    _ = Interlocked.Add(ref acceptedBytes, progress - fragmentBase); // 받아들여진 양은 조각이 끝나는 때에 셈 (거절된 조각은 progress 가 늘지 않아 셈하지 않음)
                    counts.AddStream(spec.ReadPath, 0, progress - fragmentBase);
                }

                fragmentBase = progress;
            }
        }

        lease?.NoteReadIssue("start stream planning", 0, false);
        using var sampleStop = new CancellationTokenSource();
        Task sampleTask = Task.Run(() => SampleLoop(sampleStop.Token));
        StreamStats r;
        bool complete;
        long progressBytes = 0;
        double elapsedSeconds;
        bool cancelled = false;
        bool boundaryA;
        bool capA;
        string? otherA;
        try
        {
            try
            {
                try
                {
                    void Progress(long done, long total)
                    {
                        Interlocked.Exchange(ref progressBytes, done);
                        Interlocked.Exchange(ref remainingBytes, Math.Max(0, total - done));
                    }

                    (r, complete) = streamOps is null
                        ? _streamer.StreamCoordinated(g, issueStop.Token, Progress, CanIssue, Noted, spec.MemoryGate ? Admit : null)
                        : _streamer.StreamOpsCoordinated(g, streamOps, issueStop.Token, Progress, CanIssue, Noted, spec.MemoryGate ? Admit : null);
                }
                catch (OperationCanceledException) when (Volatile.Read(ref boundaryStopped) != 0 || Volatile.Read(ref bulkStopped) != 0 || Volatile.Read(ref capStopped) != 0 || Volatile.Read(ref otherStop) is not null)
                {
                    r = new StreamStats(Interlocked.Read(ref progressBytes), 0, 0, Stopwatch.GetElapsedTime(startedAt, _env.Timestamp()).TotalSeconds, Aborted: true);
                    complete = false;
                }
            }
            finally
            {
                sampleStop.Cancel(); // 원본처럼 표본 작업을 멈추고 합류한 뒤에 플래그를 읽어 종료 사유를 정함 (진행 중이던 표본이 경계·상한을 세울 수 있음)
                try
                {
                    sampleTask.GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    // 표본 추출은 스트림과 함께 멈췄습니다.
                }
            }

            elapsedSeconds = Stopwatch.GetElapsedTime(startedAt, _env.Timestamp()).TotalSeconds;
            (boundaryA, capA, otherA) = (Volatile.Read(ref boundaryStopped) != 0, Volatile.Read(ref capStopped) != 0, Volatile.Read(ref otherStop)); // 경계·상한 플래그를 먼저 읽고 취소를 판정
            if (!boundaryA && !capA && otherA is null)
            {
                cancelled = !complete || r.Aborted || streamStop.IsCancellationRequested || !CanIssue();
                otherA = Volatile.Read(ref otherStop); // 마지막 확인 중 메모리 게이트가 닫혔으면 사유만 덧붙임
            }
        }
        finally
        {
            _ = readYield?.Finish(_now()); // 낮음이 남지 않게 보통으로 되돌림 (읽는 스레드)
        }

        double mbPerSecond = elapsedSeconds > 0 ? r.Bytes / (1_000_000d * elapsedSeconds) : 0;
        if (LoadPhases is { } board)
        {
            _log.Info(StreamReadsLine(g.Name, spec.ReadPath, Interlocked.Read(ref batches), Interlocked.Read(ref requestedBytes), Interlocked.Read(ref acceptedBytes), Interlocked.Read(ref sparseBytes), elapsedSeconds, readYield?.Seconds ?? 0, board.TallyOf(g.Name).Since(tallyBefore), headroom));
        }

        return new StreamOutcome(r, elapsedSeconds, mbPerSecond, boundaryA, capA, otherA, cancelled && Volatile.Read(ref bulkStopped) == 0, readYield?.Seconds ?? 0, boundary, Volatile.Read(ref bulkStopped) != 0, bulkAt);
    }
}
