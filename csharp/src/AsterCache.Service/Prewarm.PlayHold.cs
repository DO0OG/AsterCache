using AsterCache.Core.Logging;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Windows;

namespace AsterCache.Service;

/// Prewarmer 가 게임이 실행되는 동안 쓰는 공용 접근 코드: 목록을 배치 단위로 순회하는 Walk, 이 플레이에서 캐시에 없던·메모리에 있는 범위를 기억하는 KeepMemory, 두 패스 다시 접근 (TouchRemembering).
/// 게임 시작 시 접근 (Prewarm.StartTouch) 와 실행 중 유지 회차 (Prewarm.PlayTouch) 가 함께 씁니다.
public sealed partial class Prewarmer
{
    // 게임이 쓰는 파일의 매핑을 유지하지 않은 사유 (PrewarmEnv.HoldRules 가 돌려주고 시작 줄이 사유별로 바이트를 남김).
    internal const string HoldWrittenNoHistory = "written file: not enough size history";
    internal const string HoldWrittenShrank = "written file: shrank before";
    internal const string HoldWrittenUpdated = "written file: game updated or update unknown";

    // 캐시 없는 읽기가 많아 매핑을 유지하면 손해가 큰 파일의 매핑을 유지하지 않은 사유 (시작 줄이 바이트를 남김).
    internal const string HoldNoCacheRead = "read without the cache";

    /// 접근에서 _touchSerial 을 놓지 않고 이어 처리하는 배치 수: 이 수만큼 읽은 뒤 잠금을 놓아 다른 접근 (다른 실행 파일의 게임 시작 시 접근) 이 끼어들 수 있게 합니다. 잠금을 다시 잡을 때마다 하드 폴트 기준값을 새로 잡습니다 (조회 2 회).
    public const int HoldLockBatches = 8;

    /// 한 배치의 크기: 이만큼 읽을 때마다 하드 폴트를 조회하고 (경계) 다음 배치로 넘어갑니다.
    public const long HoldBatchBytes = 16L << 20;

    /// 캐시에 없는 조각을 건너뛰는 다시 접근 한 번에서 디스크에서 읽는 양의 상한: 32 MiB (StandbyTouch.DiskReadStopBytes 와 같은 값). 넘으면 그 회차는 거기서 끝납니다.
    public const long KeepDiskReadCapBytes = 32L << 20;

    private readonly object _touchSerial = new(); // 이 프로세스의 하드 폴트 누계로 경계를 판정하는 일 (게임 시작 시 접근, 매핑 유지, 캐시 점검, 다시 접근) 이 겹치지 않게
    private readonly Dictionary<string, KeepMemory> _keepMemory = new(StringComparer.OrdinalIgnoreCase); // 게임별로 이 플레이에서 캐시에 없는 것으로 기억한 범위, _gate 로 보호

    private GameSettings? GameOf(string name) => _games.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));

    // 읽는 스레드의 I/O 우선순위와 CPU 우선순위를 이 범위 안에서만 낮춥니다 (게임의 읽기와 CPU 를 경쟁하지 않게). 스레드 배경 모드는 메모리 우선순위까지 낮추므로 쓰지 않습니다.
    private sealed class LowPriorityReader : IDisposable
    {
        private readonly PrewarmEnv _env;
        private readonly Thread _thread = Thread.CurrentThread;
        private readonly ThreadPriority _before;

        public LowPriorityReader(PrewarmEnv env)
        {
            _env = env;
            _before = _thread.Priority;
            _thread.Priority = ThreadPriority.BelowNormal;
            _ = env.SetReadIoLow(true);
        }

        public void Dispose()
        {
            _ = _env.SetReadIoLow(false);
            _thread.Priority = _before;
        }
    }

    // ---- 목록을 배치 단위로 순회하며 캐시에 없는 조각을 건너뜀 (매핑 유지와 지금의 다시 접근이 함께 씀) ----

    /// 한 배치를 처리한 결과: 시작한 범위 수, 만진 바이트, 디스크에서 읽힌 바이트 (예산에 빼는 양), 디스크 읽기가 섞여 경계로 보고 멈췄는가, 하드 폴트 수를 읽지 못해 계측하지 못한 배치인가 (그러면 Walk 가 바로 끝냄), 로딩 판정에 넘길 계측된 디스크 읽기.
    private readonly record struct WalkStep(int Processed, long Consumed, long Disk, bool Boundary, bool Unmeasured = false, long NotedDisk = 0);

    private sealed record WalkResult(List<ReadOp> Kept, List<ReadOp> Missing, List<ReadOp> Hit, long Disk, int Boundaries, long SkippedBytes, long LeftBytes, bool CapReached, bool Stopped, List<ReadOp> Unvisited, bool Unmeasured = false, long NotedDisk = 0);

    // 목록을 중요한 쪽부터 HoldBatchBytes 씩 처리합니다. 경계를 만나면 (skipSameFile 이면) 그 파일의 이어지는 범위 (목록에서 바로 뒤따르는 같은 파일의 범위) 를 건너뛰고 다음 범위로 계속하며,
    // 디스크에서 읽은 양이 diskCap 을 넘으면 거기서 끝냅니다. mayContinue 가 거짓이 되면 (가용 메모리가 하한에 닿음) 멈춥니다.
    // playRoom 이 있으면 (플레이 합계가 있는 다시 매핑 유지·이어서 매핑 유지) 묶음을 남은 합계 (playRoom - 이 단계에서 읽은 양) 에 맞춰 줄이고, 남은 합계가 없으면 거기서 끝냅니다 (요청이 합계를 넘지 않게).
    private static WalkResult Walk(IReadOnlyList<ReadOp> reads, long diskCap, CancellationToken ct, Func<bool> mayContinue, Func<IReadOnlyList<ReadOp>, WalkStep> step, bool skipSameFile = true, long? playRoom = null)
    {
        List<ReadOp> rest = [.. reads.Where(r => r.Length > 0)];
        List<ReadOp> kept = [];
        List<ReadOp> missing = []; // 경계를 만난 범위와 건너뛴 이어지는 범위: 호출한 쪽이 캐시에 없는 것으로 기억할 수 있게
        List<ReadOp> hit = []; // 그 가운데 경계를 만난 (메모리에 없다고 확인한) 범위만
        int next = 0;
        long disk = 0;
        long noted = 0;
        bool unmeasured = false;
        long skipped = 0;
        int boundaries = 0;
        string? skipPath = null;
        bool capReached = false;
        bool stopped = false;
        while (next < rest.Count)
        {
            if (ct.IsCancellationRequested || !mayContinue())
            {
                stopped = true;
                break;
            }

            if (skipPath is not null)
            {
                for (; next < rest.Count && string.Equals(rest[next].Path, skipPath, StringComparison.OrdinalIgnoreCase); next++)
                {
                    skipped += rest[next].Length;
                    missing.Add(rest[next]);
                }

                skipPath = null;
                continue;
            }

            long batchBytes = playRoom is { } room ? Math.Min(HoldBatchBytes, room - disk) : HoldBatchBytes;
            if (batchBytes <= 0)
            {
                capReached = true;
                break;
            }

            List<ReadOp> batch = TakeBatch(rest, ref next, batchBytes);
            WalkStep s = step(batch);
            disk += s.Disk;
            noted += s.NotedDisk;
            if (s.Boundary)
            {
                boundaries++;
                kept.AddRange(PrefetchStreamer.Head(batch, s.Consumed));
                int started = Math.Clamp(s.Processed, 1, batch.Count);
                List<ReadOp> tail = batch.GetRange(started, batch.Count - started);
                skipped += Math.Max(0, batch.Sum(o => o.Length) - s.Consumed - tail.Sum(o => o.Length)); // 경계를 만난 범위의 읽지 않은 나머지
                rest.InsertRange(next, tail);
                skipPath = skipSameFile ? batch[started - 1].Path : null; // 같은 파일의 이어지는 범위를 건너뛰는 것은 매핑 유지만 (다시 접근은 경계가 난 범위 하나만 뺌)
                missing.Add(batch[started - 1]);
                hit.Add(batch[started - 1]);
            }
            else
            {
                kept.AddRange(batch);
            }

            if (s.Unmeasured)
            {
                unmeasured = true; // 디스크 읽기를 가려내지 못한 배치: 같은 단계에서 뒤쪽 범위를 더 발행하지 않고 남김
                break;
            }

            if (disk > diskCap)
            {
                capReached = true;
                break;
            }
        }

        List<ReadOp> unvisited = [.. rest.Skip(next)]; // 끝낼 때까지 단계가 닿지 않은 범위: 호출한 쪽이 이어서 매핑을 유지할 수 있게
        return new WalkResult(kept, missing, hit, disk, boundaries, skipped, unvisited.Sum(o => o.Length), capReached, stopped, unvisited, unmeasured, noted);
    }

    // rest[next..] 에서 batchBytes 만큼 떼어 냅니다 (걸친 범위는 잘라 나머지를 남김).
    private static List<ReadOp> TakeBatch(List<ReadOp> rest, ref int next, long batchBytes)
    {
        List<ReadOp> batch = [];
        long room = batchBytes;
        while (next < rest.Count && room > 0)
        {
            ReadOp op = rest[next];
            if (op.Length <= room)
            {
                batch.Add(op);
                room -= op.Length;
                next++;
            }
            else
            {
                batch.Add(new ReadOp(op.Path, op.Offset, room));
                rest[next] = new ReadOp(op.Path, op.Offset + room, op.Length - room);
                room = 0;
            }
        }

        return batch;
    }

    // 만진 바이트가 consumed 일 때 시작한 범위 수 (경계가 있던 범위까지).
    private static int RangesStarted(IReadOnlyList<ReadOp> batch, long consumed)
    {
        long before = 0;
        for (int i = 0; i < batch.Count; i++)
        {
            if (before >= consumed)
            {
                return Math.Max(1, i);
            }

            before += batch[i].Length;
        }

        return batch.Count;
    }

    // ---- 두 패스 다시 접근 (매핑을 유지하지 않는 게임) ----

    /// 이 플레이에서 알게 된 범위: 메모리에 있다고 확인한 범위 목록 (회차는 이 범위 목록만 접근함), 캐시에 없는 것으로 확인한 구멍 (다시 접근하지 않음, 이 플레이 동안), 범위 목록 밖 다시 확인의 디스크 읽기 누적.
    /// 같은 게임의 다른 실행 파일이 시작돼도 이어 쓰고 등록 실행 파일이 모두 끝나면 버립니다. 게임 시작 시 접근과 유지 회차가 같은 객체를 동시에 고칠 수 있으므로 읽고 쓰는 모든 경로가 자기 잠금 안에서 돕니다.
    private sealed class KeepMemory
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, List<(long Start, long End)>> _missing = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<(long Start, long End)>> _resident = new(StringComparer.OrdinalIgnoreCase);
        private long _missingBytes;
        private long _diskBytes;
        private long _listBytes;

        /// 기억한 캐시에 없는 구멍의 합.
        public long MissingBytes
        {
            get
            {
                lock (_lock)
                {
                    return _missingBytes;
                }
            }
        }

        /// 이 플레이에서 이 접근이 디스크에서 읽은 양의 합.
        public long DiskBytes
        {
            get
            {
                lock (_lock)
                {
                    return _diskBytes;
                }
            }
        }

        /// 접근하려던 목록의 크기 (가장 큰 값).
        public long ListBytes
        {
            get
            {
                lock (_lock)
                {
                    return _listBytes;
                }
            }
        }

        public void AddDisk(long bytes)
        {
            lock (_lock)
            {
                _diskBytes += bytes;
            }
        }

        public void NoteListBytes(long bytes)
        {
            lock (_lock)
            {
                _listBytes = Math.Max(_listBytes, bytes);
            }
        }

        /// 범위 목록의 크기 (메모리에 있다고 확인한 범위의 합).
        public long ResidentBytes()
        {
            lock (_lock)
            {
                return _resident.Values.Sum(set => set.Sum(r => r.End - r.Start));
            }
        }

        /// 캐시에 없는 것으로 확인한 구멍을 더합니다 (범위 목록에서도 뺌).
        public void AddMissing(ReadOp op)
        {
            lock (_lock)
            {
                _missingBytes += RangeSets.Uncovered(SetOf(_missing, op.Path), op.Offset, op.Offset + op.Length).Sum(u => u.To - u.From);
                RangeSets.Add(SetOf(_missing, op.Path), op.Offset, op.Offset + op.Length);
                RangeSets.Remove(SetOf(_resident, op.Path), op.Offset, op.Offset + op.Length);
            }
        }

        public void AddResident(ReadOp op)
        {
            lock (_lock)
            {
                RangeSets.Add(SetOf(_resident, op.Path), op.Offset, op.Offset + op.Length);
            }
        }

        /// old 범위들을 범위 목록에서 빼고 now 범위들을 더합니다 (보호 패스가 확인한 범위로 범위 목록을 바꿈: 확인하지 못한 범위는 범위 목록에서 제외되어 범위 목록 밖이 됨).
        public void Replace(IReadOnlyList<ReadOp> old, IReadOnlyList<ReadOp> now)
        {
            lock (_lock)
            {
                foreach (ReadOp op in old)
                {
                    RangeSets.Remove(SetOf(_resident, op.Path), op.Offset, op.Offset + op.Length);
                }

                foreach (ReadOp op in now)
                {
                    RangeSets.Add(SetOf(_resident, op.Path), op.Offset, op.Offset + op.Length);
                }
            }
        }

        /// 범위 목록에서 뺍니다 (구멍으로 기억하지는 않음: 다음에 범위 목록 밖을 다시 확인할 때 메모리에 다시 올라와 있으면 돌아옴).
        public void RemoveResident(ReadOp op)
        {
            lock (_lock)
            {
                RangeSets.Remove(SetOf(_resident, op.Path), op.Offset, op.Offset + op.Length);
            }
        }

        /// 목록에서 기억한 구멍을 뺀 나머지 (순서 그대로).
        public List<ReadOp> Without(IReadOnlyList<ReadOp> reads)
        {
            lock (_lock)
            {
                return Subtract(reads, _missing);
            }
        }

        /// 목록에서 구멍과 범위 목록을 뺀 나머지 (범위 목록 밖: 아직 확인하지 않았거나 경계 뒤로 남은 범위, 순서 그대로).
        public List<ReadOp> Unconfirmed(IReadOnlyList<ReadOp> reads)
        {
            lock (_lock)
            {
                return Subtract([.. Subtract(reads, _missing)], _resident);
            }
        }

        /// 목록에서 메모리에 있다고 확인한 범위만 (순서 그대로).
        public List<ReadOp> ResidentWithin(IReadOnlyList<ReadOp> reads)
        {
            lock (_lock)
            {
                List<ReadOp> within = [];
                foreach (ReadOp op in reads)
                {
                    if (!_resident.TryGetValue(op.Path, out List<(long Start, long End)>? set))
                    {
                        continue;
                    }

                    long cursor = op.Offset;
                    long end = op.Offset + op.Length;
                    foreach ((long from, long to) in RangeSets.Uncovered(set, op.Offset, end)) // 확인하지 못한 빈 곳 사이사이가 확인된 범위
                    {
                        if (from > cursor)
                        {
                            within.Add(new ReadOp(op.Path, cursor, from - cursor));
                        }

                        cursor = to;
                    }

                    if (cursor < end)
                    {
                        within.Add(new ReadOp(op.Path, cursor, end - cursor));
                    }
                }

                return within;
            }
        }

        private static List<ReadOp> Subtract(IReadOnlyList<ReadOp> reads, Dictionary<string, List<(long Start, long End)>> sets)
        {
            List<ReadOp> kept = [];
            foreach (ReadOp op in reads)
            {
                if (!sets.TryGetValue(op.Path, out List<(long Start, long End)>? set))
                {
                    kept.Add(op);
                    continue;
                }

                kept.AddRange(RangeSets.Uncovered(set, op.Offset, op.Offset + op.Length).Select(u => new ReadOp(op.Path, u.From, u.To - u.From)));
            }

            return kept;
        }

        private static List<(long Start, long End)> SetOf(Dictionary<string, List<(long Start, long End)>> sets, string path)
        {
            if (!sets.TryGetValue(path, out List<(long Start, long End)>? set))
            {
                sets[path] = set = [];
            }

            return set;
        }
    }

    private KeepMemory KeepMemoryOf(string game)
    {
        lock (_gate)
        {
            if (!_keepMemory.TryGetValue(game, out KeepMemory? memory))
            {
                _keepMemory[game] = memory = new KeepMemory();
            }

            return memory;
        }
    }

    // 직렬화 잠금을 잡았다 놓는 묶음: 읽는 일을 조각 묶음 (GroupBytes, HoldLockBatches) 마다 놓아 다른 접근 (다른 실행 파일의 게임 시작 시 접근) 이 끼어들 수 있게 합니다.
    // 잠금을 잡을 때마다 StandbyTouch.Round 를 새로 시작해 이 프로세스의 하드 폴트 기준값을 새로 잡습니다 (놓은 사이 다른 스레드가 낸 읽기가 섞이지 않게).
    private sealed class SerialGroup(object gate) : IDisposable
    {
        private IDisposable? _round;
        private bool _locked;

        public int Batches { get; private set; }

        public void Enter()
        {
            if (_locked)
            {
                return;
            }

            Monitor.Enter(gate);
            (_locked, Batches) = (true, 0);
            _round = StandbyTouch.Round();
        }

        public void CountBatch() => Batches++;

        /// 잠금을 놓고 아주 짧게 양보합니다: 잠금 (Monitor) 은 공정하지 않아 놓자마자 다시 잡으면 기다리던 스레드 (다른 실행 파일의 게임 시작 시 접근) 가 차례를 못 얻으므로, 놓은 뒤 한 번 양보해 대기자가 잡게 합니다. 다시 잡는 것은 Enter 가 함.
        public void Release()
        {
            if (!_locked)
            {
                return;
            }

            Exit();
            Thread.Sleep(1);
        }

        public void Exit()
        {
            if (!_locked)
            {
                return;
            }

            _round?.Dispose();
            _round = null;
            Monitor.Exit(gate);
            _locked = false;
        }

        public void Dispose() => Exit();
    }

    /// 두 패스 접근 한 번의 합계: 메모리에 있던 바이트, 이번에 접근하려던 바이트 (구멍을 뺀 목록), 찾기 패스가 읽은 바이트와 순서 패스가 접근한 바이트, 디스크 읽기, 새로 확인한 경계 수, 걸린 시간·CPU·뷰·조회·하드 폴트·오류,
    /// 찾기가 확인하지 않고 남긴 바이트, 찾기가 회차 상한에 닿았는가, 새 범위를 찾지 않았는가 (플레이 상한 뒤).
    /// 범위 목록 크기 (회차 뒤), 경계 때문에 뺀 양, 이번 회차에 구멍으로 뺀 양, 순서 패스와 찾기 패스의 시간·CPU 는 로그용입니다.
    private sealed record RememberTally(long InMemory, long Total, long Found, long Ordered, long Disk, int Boundaries, double Seconds, double Cpu, int Maps, int Checks, long HardFaults, int Errors, long Left, bool CapReached, bool FindSkipped,
        long SetBytes = 0, long BoundaryCut = 0, long Holes = 0, double OrderSeconds = 0, double OrderCpu = 0, double FindSeconds = 0, double FindCpu = 0, bool OrderCapReached = false);

    /// 순서 패스 하나의 결과: 만진 바이트, 디스크 읽기, 경계 수, 걸린 시간·CPU, 뷰·조회·하드 폴트·오류.
    private readonly record struct PassTally(long Bytes, long Disk, int Boundaries, double Seconds, double Cpu, int Maps, int Checks, long HardFaults, int Errors, bool CapReached = false);

    // 한 배치를 순서 패스로 만집니다: 마지막 조회 뒤 만진 구간의 디스크 읽기도 셈.
    private TouchResult TouchBatch(IReadOnlyList<ReadOp> batch, CancellationToken ct)
    {
        TouchResult r = _env.TouchRanges(batch, ct);
        TouchResult tail = StandbyTouch.Settle();
        r = r with { DiskBytes = r.DiskBytes + tail.DiskBytes, HardFaults = r.HardFaults + tail.HardFaults, Checks = r.Checks + tail.Checks };
        return tail.End == TouchEnd.Completed || r.End != TouchEnd.Completed ? r : r with { End = tail.End, Reason = tail.Reason };
    }

    // 순서 패스: ranges (중요도 순서) 를 덜 중요한 것부터 다시 접근해 가장 중요한 것이 대기 목록의 가장 새 자리에 오게 합니다. 속도 제한도 일시 중지도 없습니다 (낮은 CPU·I/O 우선순위는 호출한 쪽이 이미 걺).
    // 직렬화 잠금은 HoldLockBatches 배치마다 놓고 한 번 양보한 뒤 다시 잡습니다 (속도 제한으로 일시 중지하지 않음). 배치가 디스크 읽기를 만나면 (그 사이 밀려났음) 그 범위 하나만 범위 목록에서 빼고 (구멍으로 기억하지 않고 같은 파일의 뒤 범위도 건드리지 않음) 계속합니다.
    // stopAtBoundary 이면 (경기 안 로딩 중) 읽기 상한 (KeepOrderDiskCapBytes) 에 더해 디스크 읽기가 난 (경계) 배치에서도 끝냅니다: 호출한 쪽이 이번에 메모리에 있다고 확인한 범위만 넘기므로 경계는 그 사이 밀려난 경우뿐이고, 조회 잡음 (배치마다 +1 쯤의 하드 폴트) 은 경계가 아니라 멈추지 않습니다.
    // 경계가 아니어도 읽기 합이 상한을 넘으면 끝나므로 (흩어진 빈 블록이 여러 배치에 있는 경우) 일반 회차보다 많이 읽지 않습니다.
    private PassTally OrderPass(IReadOnlyList<ReadOp> ranges, KeepMemory memory, SerialGroup group, CancellationToken ct, bool stopAtBoundary = false)
    {
        bool hitBoundary = false;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        TouchResult sum = new(0, 0, 0, 0, TouchEnd.Completed);
        WalkResult walk = Walk(LadderOrder.Reverse(ranges), KeepOrderDiskCapBytes, ct, () => !hitBoundary, batch => // 회차당 읽기 상한 (보호 패스가 이미 가장 중요한 것부터 범위 목록 전체에 접근했으므로 여기서 끝나도 가장 중요한 쪽의 보호는 깨지지 않음)
        {
            group.Enter();
            TouchResult r = TouchBatch(batch, ct);
            sum = new TouchResult(sum.Bytes + r.Bytes, sum.Seconds + r.Seconds, sum.SlowPieces + r.SlowPieces, sum.Errors + r.Errors, r.End, sum.DiskBytes + r.DiskBytes, sum.SkippedBytes + r.SkippedBytes,
                sum.CpuSeconds + r.CpuSeconds, sum.Maps + r.Maps, sum.HardFaults + r.HardFaults, r.Reason, sum.Checks + r.Checks, null);
            bool boundary = r.End == TouchEnd.NeedsDiskReads;
            hitBoundary |= boundary && stopAtBoundary;
            group.CountBatch();
            if (group.Batches >= HoldLockBatches)
            {
                group.Release();
            }

            long consumed = boundary ? r.Bytes + r.SkippedBytes : batch.Sum(o => o.Length);
            return new WalkStep(boundary ? RangesStarted(batch, consumed) : batch.Count, consumed, r.DiskBytes, boundary);
        }, skipSameFile: false);
        group.Exit();
        foreach (ReadOp op in walk.Missing)
        {
            memory.RemoveResident(op); // 그 사이 밀려난 범위 하나: 범위 목록에서만 뺌
        }

        return new PassTally(sum.Bytes, walk.Disk, walk.Boundaries, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds, sum.CpuSeconds, sum.Maps, sum.Checks, sum.HardFaults, sum.Errors, walk.CapReached);
    }

    // 목록 (중요도 순서) 에서 기억한 구멍을 빼고 접근합니다. 회차는 범위 목록 P (메모리에 있다고 확인한 범위, 중요도 순서) 가 비어 있지 않으면 이 순서로 돕니다.
    // 1) 보호 패스: P 를 가장 중요한 것부터 순회하며 접근합니다 (ResidentFinder, 가장 중요한 쪽이 회차 시작과 함께 바로 다시 접근됨). 캐시에 없는 조각은 하드 폴트 조회로 싸게 알아채 그 조각과 뒤 8 MiB 만 P 에서 빼고 계속하고,
    //    이어진 두 지점이 빠졌으면 경계로 보아 그 뒤 (덜 중요한 쪽) 를 모두 P 에서 빼고 끝냅니다. 이 패스의 디스크 읽기가 KeepProtectDiskCapBytes 를 넘어도 같습니다 (그 지점을 경계로 봄).
    // 2) 순서 패스: 보호 패스 뒤 남은 P 만 덜 중요한 것부터 가장 중요한 것까지 다시 만져 가장 중요한 것이 대기 목록의 가장 새 자리에 오게 합니다. 읽기가 나면 그 범위만 P 에서 빼고 계속하되, 읽기가 회차당 KeepOrderDiskCapBytes 를 넘으면 거기서 끝납니다 (보호 패스가 먼저 돌았으므로 중단해도 가장 중요한 쪽의 보호는 깨지지 않음).
    // 3) 범위 목록 밖 다시 확인 (findNew, 곧 플레이 누적 상한 안일 때만): 1)·2) 가 끝난 뒤에, P 에 없는 범위 (아직 확인하지 않았거나 경계·건너뛴 구간) 를 중요한 순서로 조금 확인해 메모리에 있으면 P 에 넣습니다.
    //    디스크 읽기는 회차 diskCap (P 가 비어 있으면 KeepEmptySetRoundDiskCapBytes), 플레이 KeepPlayDiskCapBytes 안이고 플레이 누적에는 이 읽기만 셉니다. 한 지점만 빠졌으면 그 조각을 구멍으로 기억하고 계속, 이어진 두 지점이면 경계로 보아 그 뒤는 이번에 확인하지 않습니다.
    // P 가 비어 있던 회차 (게임 시작 시 접근 뒤 첫 회차) 는 3) 만 돌고, 찾기가 모은 범위를 한 번 더 순서 패스로 접근해 순서를 바로잡습니다 (방금 확인한 범위라 읽기가 없어야 함).
    // loading (경기 중 로딩, 실행 파일 시작 없이 신호로 잡힌 로딩) 이면 디스크 읽기를 줄입니다: 보호 패스와 범위 목록이 비었을 때의 찾기 패스는 상한 KeepLoadingProtectDiskCapBytes, 범위 목록이 있으면 범위 목록 밖 찾기는 하지 않고,
    // 보호 패스가 상한이나 경계에서 멈춰도 확인하지 못한 범위를 범위 목록에서 빼지 않고 (캐시에 없는 것으로 확인한 조각만 뺌), 순서 패스는 이번에 확인한 범위에만 돌아 경계 배치나 읽기 상한 (KeepOrderDiskCapBytes) 에서 끝납니다. 메모리에 있는 범위에 다시 접근하는 일은 그대로 돕니다.
    private RememberTally TouchRemembering(IReadOnlyList<ReadOp> importanceOrdered, KeepMemory memory, bool findNew, long diskCap, CancellationToken ct, bool loading = false)
    {
        memory.NoteListBytes(importanceOrdered.Sum(o => o.Length));
        List<ReadOp> candidates = memory.Without(importanceOrdered);
        long total = candidates.Sum(o => o.Length);
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        List<ReadOp> set = memory.ResidentWithin(candidates);
        using var group = new SerialGroup(_touchSerial);
        FindResult? protect = null;
        PassTally order = default;
        if (set.Count > 0)
        {
            group.Enter();
            protect = _env.FindResident(set, loading ? KeepLoadingProtectDiskCapBytes : KeepProtectDiskCapBytes, ct, (bytes, seconds) =>
            {
                group.Release(); // 묶음마다 잠금을 놓고 한 번 양보해 다른 접근이 끼어들 수 있게 (일시 중지하는 것은 아님)
                group.Enter();
            });
            group.Exit();
            if (!loading)
            {
                memory.Replace(set, protect.Resident); // 확인한 범위만 P 에 남음: 캐시에 없는 조각·건너뛴 구간·경계 뒤는 P 에서 제외되어 범위 목록 밖이 됨
            }
            else
            {
                foreach (ReadOp op in protect.Missing)
                {
                    memory.RemoveResident(op); // 캐시에 없는 것으로 확인한 조각만 뺌: 상한 때문에 확인하지 못한 범위는 범위 목록에 그대로 둠
                }
            }

            order = OrderPass(loading ? protect.Resident : memory.ResidentWithin(candidates), memory, group, ct, loading);
        }

        FindResult? f = null;
        PassTally fresh = default;
        long holes = 0;
        List<ReadOp> outside = findNew && (!loading || set.Count == 0) && !ct.IsCancellationRequested ? memory.Unconfirmed(candidates) : []; // 경기 중 로딩 중에는 범위 목록이 비었을 때만 찾음 (그래야 시작 직후 첫 회차가 범위 목록을 만듦)
        if (outside.Count > 0)
        {
            group.Enter();
            f = _env.FindResident(outside, loading ? KeepLoadingProtectDiskCapBytes : set.Count == 0 ? KeepEmptySetRoundDiskCapBytes : diskCap, ct, (bytes, seconds) =>
            {
                group.Release();
                group.Enter();
            });
            group.Exit();
            foreach (ReadOp op in f.Missing)
            {
                memory.AddMissing(op);
                holes += op.Length;
            }

            foreach (ReadOp op in f.Resident)
            {
                memory.AddResident(op);
            }

            if (set.Count == 0 && f.Resident.Count > 0)
            {
                fresh = OrderPass(f.Resident, memory, group, ct, loading);
            }
        }

        memory.AddDisk(f?.DiskBytes ?? 0); // 플레이 누적 상한에는 범위 목록 밖 다시 확인의 읽기만 셈 (보호·순서 패스는 각자의 방어가 있음)
        long found = (protect?.Bytes ?? 0) + (f?.Bytes ?? 0);
        long foundDisk = (protect?.DiskBytes ?? 0) + (f?.DiskBytes ?? 0);
        long inMemory = Math.Max(0, found - foundDisk);
        long disk = foundDisk + order.Disk + fresh.Disk;
        long boundaryCut = (protect?.LeftBytes ?? 0) + (f is { BoundaryHit: true } ? f.LeftBytes : 0);
        double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
        return new RememberTally(inMemory, total, found, order.Bytes + fresh.Bytes, disk, (protect?.Boundaries ?? 0) + (f?.Boundaries ?? 0) + order.Boundaries + fresh.Boundaries, elapsed,
            order.Cpu + fresh.Cpu + (protect?.CpuSeconds ?? 0) + (f?.CpuSeconds ?? 0), order.Maps + fresh.Maps + (protect?.Maps ?? 0) + (f?.Maps ?? 0), order.Checks + fresh.Checks + (protect?.Checks ?? 0) + (f?.Checks ?? 0),
            order.HardFaults + fresh.HardFaults + (protect?.HardFaults ?? 0) + (f?.HardFaults ?? 0), order.Errors + fresh.Errors + (protect?.Errors ?? 0) + (f?.Errors ?? 0), f?.LeftBytes ?? 0, f?.CapReached ?? false, !findNew,
            memory.ResidentBytes(), boundaryCut, holes, order.Seconds + fresh.Seconds, order.Cpu + fresh.Cpu, (protect?.Seconds ?? 0) + (f?.Seconds ?? 0), (protect?.CpuSeconds ?? 0) + (f?.CpuSeconds ?? 0), order.CapReached || fresh.CapReached);
    }

    // 로그에 붙는 회차 설명: 범위 목록 크기, 경계 때문에 뺀 양, 이번에 구멍으로 뺀 양, 두 패스의 시간과 CPU.
    private static string TallyDetail(RememberTally t) =>
        $", set {t.SetBytes >> 20} MiB, {t.BoundaryCut >> 20} MiB cut off by a boundary, {t.Holes >> 20} MiB left out as holes, order pass {t.OrderSeconds:F1} s (cpu {t.OrderCpu:F1} s), find pass {t.FindSeconds:F1} s (cpu {t.FindCpu:F1} s){(t.OrderCapReached ? ", order pass stopped at the disk read cap" : string.Empty)}";

    // 게임 실행 파일이 시작할 때 역순 다시 읽기 순서로 접근하다 경계에서 멈춘 경우: 첫 경계에서 끝내지 않고 같은 두 패스로 목록에 접근합니다 (새로 캐시에 없는 것으로 확인된 범위는 같은 기억에 더함).
    // 다른 게임의 먼저 재사용될 양은 메모리에 있던 만큼 줄입니다. 호출하는 쪽이 _touchSerial 을 쥐지 않은 채 부릅니다 (두 패스가 묶음마다 직접 잡고 놓음).
    // findNew 가 false 이면 (같은 게임의 다른 프로세스가 이미 실행 중) 범위 목록 밖 범위를 디스크에서 확인하지 않고 이미 메모리에 있다고 아는 범위만 접근합니다.
    private void TouchAfterStartBoundary(GameSettings game, IReadOnlyList<ReadOp> readOrder, string exe, CancellationToken stop, bool findNew = true)
    {
        KeepMemory memory = KeepMemoryOf(game.Name);
        long availMib = _env.AvailableRamMib();
        IReadOnlyList<ReadOp> ordered = PrefetchStreamer.Head(WithoutSparse(_solar.ImportanceOrder(game, readOrder)), (long)(Math.Max(0, availMib) * PlayTouchAvailableFraction) << 20); // 스파스 범위는 접근하지 않으므로 상한을 먹지 않게 자르기 전에 뺌
        RememberTally t = TouchRemembering(ordered, memory, findNew && memory.DiskBytes < KeepPlayDiskCapBytes, KeepRoundDiskCapBytes, stop);
        NoteServiceRead(game, t.Disk);
        if (t.Boundaries == 0 && !t.CapReached && !t.FindSkipped && !stop.IsCancellationRequested)
        {
            lock (_touchSerial)
            {
                _ = _solar.Order(game, readOrder, stop, startExe: exe); // 경계가 없음 (캐시 미스 표시가 낡았거나 앞의 판정이 잡음으로 멈춤): 처음부터 역순 다시 읽기 한 번
            }

            return;
        }

        _solar.NoteKept(game.Name, t.InMemory);
        _log.Info($"{game.Name}: cache touched at game start ({exe}) past the first missing stretch: {t.InMemory >> 20} MiB of {t.Total >> 20} MiB in memory (found {t.Found >> 20} MiB, ordered {t.Ordered >> 20} MiB), in {t.Seconds:F1} s (cpu {t.Cpu:F1} s, {t.Maps} views, {t.Checks} checks), {t.Disk >> 20} MiB read from disk ({t.HardFaults} hard faults), {t.Boundaries} missing stretches remembered ({memory.MissingBytes >> 20} MiB of the list in all){(t.Left > 0 ? $", {t.Left >> 20} MiB left unconfirmed" : string.Empty)}{TallyDetail(t)}, left to the rewarm check{(findNew ? string.Empty : ", disk reads skipped (the game is already running)")}");
    }

    // 표본 확인 (기록용): 메모리에 없는 조각이 있었을 때 목록 전체에서 고른 16 곳이 메모리에 있는지를 로그 꼬리 (앞에 쉼표) 로 남깁니다. 실패해도 빈 문자열.
    private string HoldProbe(IReadOnlyList<ReadOp> reads, long total, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<(ReadOp Op, long Offset)> picks = KeepProbe.Pick(reads);
            return picks.Count > 0 && _env.KeepProbeSamples([.. picks.Select(p => p.Op)], ct) is { } faults ? ", " + KeepProbe.Describe(picks, faults, total) : string.Empty;
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            return string.Empty;
        }
    }
}
