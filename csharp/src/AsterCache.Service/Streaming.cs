using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using AsterCache.Core;
using AsterCache.Core.Apply;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Plan;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Prefetch;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 게임 한 개의 선읽기 스트림. 시험은 가짜로 바꿉니다.
public interface IGameStreamer
{
    StreamStats Stream(GameSettings game);

    /// 게임 시작 스트림: 서비스가 끝날 때 stop 으로 멈춥니다. 기존 스트리머는 시작 전에만 취소를 확인합니다.
    StreamStats Stream(GameSettings game, CancellationToken stop) => stop.IsCancellationRequested ? new StreamStats(0, 0, 0, 0, Aborted: true) : Stream(game);

    /// 묶음 사이에서 stop 으로 멈출 수 있는 스트림: (읽은 만큼의 통계, 끝까지 읽었는가). progress 는 묶음마다 (읽은 바이트, 총 바이트). 기본 구현은 멈추지 않고 한 번에 읽습니다.
    (StreamStats Stats, bool Complete) Stream(GameSettings game, CancellationToken stop, Action<long, long>? progress) => (Stream(game, stop), true);

    /// 디스크 대여가 유효한 동안에만 스트림 묶음을 발행합니다.
    (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue) =>
        canIssue() ? Stream(game, stop, progress) : (new StreamStats(0, 0, 0, 0, Aborted: true), false);

    (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
        StreamCoordinated(game, stop, progress, canIssue);

    /// admit: 묶음을 내기 직전에 그 묶음의 바이트 수로 부르는 판정 (canIssue 를 포함하고 기다릴 수 있음). 마지막 묶음 뒤의 종료 확인에는 canIssue 만 부릅니다. 모르는 스트리머는 admit 없이 canIssue 만 씁니다.
    (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit) =>
        StreamCoordinated(game, stop, progress, canIssue, noteIssue);

    /// 예열 전용 스트림. maxBytes 는 메모리·스트림 예산 안에서 읽을 전체 바이트 상한입니다.
    (StreamStats Stats, bool Complete) StreamPrewarm(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes) => Stream(game, stop, progress);

    /// 끊긴 부분 예열을 이어 읽는 예열 스트림: 읽기 목록 앞쪽 skipBytes 는 이미 읽었으니 건너뜁니다 (통계 바이트는 새로 읽은 것만). 건너뛰기를 모르는 스트리머는 처음부터 읽습니다.
    (StreamStats Stats, bool Complete) StreamPrewarm(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes) => StreamPrewarm(game, stop, progress, maxBytes);

    (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue) =>
        canIssue() ? StreamPrewarm(game, stop, progress, maxBytes, skipBytes) : (new StreamStats(0, 0, 0, 0, Aborted: true), false);

    (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue, bool allowReorder) =>
        StreamPrewarmCoordinated(game, stop, progress, maxBytes, skipBytes, canIssue);

    (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue, bool allowReorder, Action<string, long, bool>? noteIssue) =>
        StreamPrewarmCoordinated(game, stop, progress, maxBytes, skipBytes, canIssue, allowReorder);

    /// afterBatch: 묶음 하나를 읽고 진행 알림을 낸 직후, 그 묶음이 요청한 읽기 목록으로 부름 (읽은 범위를 호출부가 곧바로 다시 만지게 함). 묶음을 모르는 스트리머는 부르지 않습니다.
    (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue, bool allowReorder, Action<string, long, bool>? noteIssue,
        Action<IReadOnlyList<ReadOp>>? afterBatch) =>
        StreamPrewarmCoordinated(game, stop, progress, maxBytes, skipBytes, canIssue, allowReorder, noteIssue);

    bool WasPrewarmReordered(GameSettings game) => false;

    /// 예열이 읽는 목록 (틈 메우기 제외, 부분 예열 뒤 표본을 고르는 것과 같은 기준: game 의 MaxStreamMib 로 잘린 읽은 범위), 모르면 null. 캐시를 디스크 읽기 없이 다시 만지는 사다리 (Solar) 의 대상입니다.
    IReadOnlyList<ReadOp>? PlannedPrewarmReads(GameSettings game) => null;

    /// 예열이 실제로 읽을 원래 범위의 바이트 (틈 제외), 모르면 null. 최초 메모리 게이트가 존 크기 대신 씁니다.
    long? PrewarmReadBytes(GameSettings game) => null;

    /// 부분 예열이면 실제 스트림과 같이 마지막 범위를 예산 경계에서 자른 크기입니다.
    long? PrewarmReadBytes(GameSettings game, bool partial) => PrewarmReadBytes(game);

    /// 로딩 앞부분 (tier0) 만 stop 으로 멈출 수 있게 읽습니다. 묶음 예열이 모든 게임의 앞부분을 먼저 올릴 때 씁니다. 기본은 아무것도 하지 않음.
    void StreamHead(GameSettings game, CancellationToken stop)
    {
    }

    /// 묶음별 진행을 알리는 로딩 앞부분 스트림. 기존 스트리머는 진행 알림 없이 동작합니다.
    void StreamHead(GameSettings game, CancellationToken stop, Action<long, long>? progress) => StreamHead(game, stop);

    void StreamHeadCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue)
    {
        if (canIssue())
        {
            StreamHead(game, stop, progress);
        }
    }

    void StreamHeadCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
        StreamHeadCoordinated(game, stop, progress, canIssue);

    /// 로딩 앞부분의 바이트 (원시 트레이스에 t_ms 가 있어 경계를 계산했을 때), 아니면 null.
    long? LoadHeadBytes(GameSettings game) => null;

    /// 단계 스트림: 첫 실행 파일이 흘릴 목록 (앞부분 + 첫 단계 블록), 단계 정보가 없으면 null (지금처럼 시작 목록 전체).
    IReadOnlyList<ReadOp>? PlanFirstStage(GameSettings game, CancellationToken stop) => null;

    /// 단계 스트림이 켜졌을 때 단계 정보 없는 첫 스트림이 흘릴 시작 목록 (메모리 게이트를 위해 잘라 흘림), 모르면 null (StreamCoordinated 가 스스로 만듦).
    IReadOnlyList<ReadOp>? StartOps(GameSettings game, CancellationToken stop) => null;

    /// 단계 스트림: 이후 실행 파일이 읽을 목록 (그 단계의 블록, 단계를 모르면 시작 목록 전체). 기본은 읽을 것 없음.
    StageLaterPlan PlanLaterStage(GameSettings game, string exe, CancellationToken stop) => new([], false, 0);

    /// 앞선 플레이의 로드 구간 블록 목록 (capBytes 이하, 디스크 위치 순). 목록이 없거나 쓸 블록이 없으면 null (이후 실행 파일은 지금 동작 그대로).
    LoadRefillPlan? PlanLoadRefill(GameSettings game, long capBytes, CancellationToken stop) => null;

    /// 구간별 집합 파일의 한 열쇠 (구간) 가 읽을 목록 (디스크 위치 순, 지금 파일 상태로 거른 것). 쓸 블록이 없으면 null (그 구간은 지금 동작 그대로).
    IReadOnlyList<ReadOp>? PlanLoadPhase(GameSettings game, LoadPhaseSetFile set, LoadPhaseKeySet key, CancellationToken stop) => null;

    /// 주어진 목록을 StreamCoordinated 와 같은 묶음 경로로 흘립니다. 기본은 시작 목록 전체 (StreamCoordinated).
    (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
        StreamCoordinated(game, stop, progress, canIssue, noteIssue);

    (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit) =>
        StreamOpsCoordinated(game, ops, stop, progress, canIssue, noteIssue);
}

/// 게임의 .prefetch.json 을 Python prefetch.cli 기본값 (physical, 간격 0, 파일 30% 이상이면 통째) 으로 스케줄해 PrefetchVirtualMemory 로 읽습니다.
/// 예산은 계획의 존 크기 (계획이 없거나 존이 0 이면 추적의 총 바이트) 이고, 게임별 max_stream_mib 가 상한입니다. 고정 1 GiB 는 더 큰 핫 집합을 잘랐습니다.
public sealed partial class PrefetchStreamer : IGameStreamer
{
    private sealed record TraceSourceCacheEntry(long Length, long LastWriteTicks, IReadOnlyList<TraceEvent> Rows);

    private static readonly object TraceSourceCacheLock = new();

    /// 시험용: 원시 트레이스를 실제로 파싱한 횟수 (경로별).
    internal static readonly ConcurrentDictionary<string, int> SourceTraceParses = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, TraceSourceCacheEntry> TraceSourceCache = new(StringComparer.OrdinalIgnoreCase);
    private static int _sourceCacheGeneration; // TraceSourceCache 가 바뀔 때마다 늘림 (캐시에서만 찾는 예산 추정의 재사용 키)

    internal static void ForgetRemovedGames(IEnumerable<GameSettings> games)
    {
        foreach (GameSettings game in games)
        {
            string[] paths = [AutoTracer.RawTracePath(game), AutoTracer.BootTracePath(game)];
            LoadRefillPlans.ForgetRanked(game);
            lock (TraceSourceCacheLock)
            {
                foreach (string path in paths)
                {
                    _ = TraceSourceCache.Remove(path + "|" + game.OriginRoot);
                }

                _ = Interlocked.Increment(ref _sourceCacheGeneration);
            }

            foreach (string path in paths)
            {
                _ = SourceTraceParses.TryRemove(path, out _);
            }
        }
    }

    private readonly ConcurrentDictionary<string, bool> _reordered = new(StringComparer.OrdinalIgnoreCase);

    /// 켜진 대상 게임의 예열 목록을 로딩 구간별 집합으로 바꾸는 연결 (기본 null = 지금 동작 그대로). PhaseRows 는 구간 순서대로 이은 읽기 행, PhaseMark 는 그 입력의 서명으로
    /// 둘 다 대상이 아닌 게임·꺼짐이면 null 입니다. 예열 목록 (withWarmOnly) 과 그 예산 추정만 바꾸고 시작 스트림·만지기·붙들기가 쓰는 시작 목록은 그대로입니다.
    internal static Func<GameSettings, List<TraceEvent>?>? PhaseRows { get; set; }

    internal static Func<GameSettings, string?>? PhaseMark { get; set; }

    public IReadOnlyList<ReadOp>? PlannedPrewarmReads(GameSettings game)
    {
        try
        {
            return IncumbentPrewarmOps(game, 0); // 총 예산 0: 틈 메우기 없이 계획한 목록 그대로 (마지막 범위는 예산에서 자름)
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException or PlanRejectedException)
        {
            return null;
        }
    }

    /// 예열 목록을 정한 뒤 원래 순서를 바꿀 수 있습니다 (마지막 인자는 스트림 중지 신호). 기본은 기존 순서입니다.
    public Func<GameSettings, List<ReadOp>, CancellationToken, List<ReadOp>>? Reorder { get; set; }

    public bool WasPrewarmReordered(GameSettings game) => _reordered.GetValueOrDefault(game.Name);

    public bool WasPrewarmReordered(string game) => _reordered.GetValueOrDefault(game);

    /// 계획의 존 크기 (바이트). 계획 파일이 없거나 읽을 수 없으면 null, 존이 비어 있으면 0.
    /// 잔여 재계획은 Zone 이 새로 옮길 구간뿐이라 (전부 제자리면 0), 핫셋 전체인 task 합계를 돌려줍니다.
    public static long? ZoneBytes(GameSettings game) => ZoneBytes(game, true, default, ZoneView.Plan);

    /// 게임 간 메모리 예산 배정에 쓰는 예열 목록의 바이트. ZoneBytes 와 같되, 잔여 계획은 task 합계 대신 실제 예열 목록 바이트이고 존 밖 덧붙임 행도 셉니다 (목록이 비었거나 읽히지 않을 때만 task 합계).
    /// 고정 상한·트레이 측정은 계획 범위가 의미라 ZoneBytes 를 그대로 씁니다.
    public static long? WarmBytes(GameSettings game) => ZoneBytes(game, true, default, ZoneView.Warm);

    // 존 바이트를 무엇의 크기로 볼 것인가: Plan = 계획 범위 (덧붙임 행 제외, 고정 상한·트레이), Budget = 읽기 예산 (목록 전체를 담도록 덧붙임 행 포함),
    // Warm = 게임 간 예산 배정 (Budget + 잔여 계획은 task 합계 대신 목록 바이트).
    private enum ZoneView { Plan, Budget, Warm }

    // withWarmOnly: 예열 전용 옆 파일 (가변 파일 범위) 까지 센 예열량. 시작 스트림의 예산은 false (계획 범위만).
    private static long? ZoneBytes(GameSettings game, bool withWarmOnly, CancellationToken cancellationToken, ZoneView view = ZoneView.Budget)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (withWarmOnly && view != ZoneView.Plan && PhaseMark?.Invoke(game) is not null && PhaseRows?.Invoke(game) is { } phaseRows)
            {
                return phaseRows.Sum(r => r.Length); // 구간별 집합이 예열 목록이면 그 크기가 예열 예산의 기준
            }

            PlanFile plan = PlanFile.Load(game.Plan);
            // 통째 배치 계획은 zone 이 핫보다 길고 잔여 작업에 차가운 바이트가 들어가므로, 예열 예산은 핫 범위 (order) 합으로 셈 (예산·파일 전체 승격이 zone 길이를 따라 커지지 않게)
            long planBytes = (plan.Stats.ContainsKey(WholeFileLayout.RuleKey) ? plan.Order.Sum(o => o.Clusters) : plan.IsResidual ? plan.Tasks.Sum(t => t.Clusters) : plan.Zone.Clusters) * plan.ClusterBytes;
            long plannedWarmBytes = 0;
            long volatileBytes = 0;
            var volatileByPath = new Dictionary<string, bool>(StringComparer.Ordinal); // 판정은 경로에만 달려 있어 같은 경로의 행마다 다시 하지 않음
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(game.Trace))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IReadOnlyDictionary<string, string> marked = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(game));
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (TraceEvent row in LoadRows(game, withWarmOnly, out _, cancellationToken, allowSourceRead: false, restoreSources: false)) // 길이 합만 필요: 출처 복원을 하지 않음 (행을 쪼갤 뿐 합은 같음)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (volatileByPath.TryGetValue(row.Path, out bool isVolatile) ? isVolatile : volatileByPath[row.Path] = IsVolatilePath(row.Path, marked))
                        {
                            volatileBytes += row.Length;
                        }
                        else if (view != ZoneView.Plan || !row.Overflow)
                        {
                            plannedWarmBytes += row.Length;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
            {
                // 현재 예열 목록을 읽지 못하면 계획의 존 예산을 유지합니다.
            }

            bool listIsTotal = view == ZoneView.Warm && plan.IsResidual && plannedWarmBytes + volatileBytes > 0;
            return Math.Max(listIsTotal ? 0 : planBytes, plannedWarmBytes) + volatileBytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    /// 이번에 읽을 바이트의 예산: 존 크기 (없거나 0 이면 추적 총 바이트) 를 max_stream_mib 로 자른 값. max_stream_mib 를 명시하지 않았으면 존 전체 (GameSettings.StreamCapBytes).
    public static long Budget(GameSettings game, long? zoneBytes, long traceBytes) =>
        zoneBytes is > 0 ? Math.Min(game.StreamCapBytes(zoneBytes.Value), zoneBytes.Value) : Math.Min((long)game.MaxStreamMib << 20, traceBytes);

    /// 접근 순서 앞쪽 이만큼 (게임 시작에 먼저 필요한 부분) 을 먼저 읽고 나머지는 물리 순서로. 원시 트레이스에 t_ms 가 없을 때의 값 (있으면 로딩 경계 전 tier0 바이트).
    public const long HeadBytes = 256L << 20;

    /// 이 게임의 앞부분 바이트: 로딩 경계의 tier0 (0 이면 옛 값), 경계를 모르면 HeadBytes.
    public static long HeadBytesOf(GameSettings game) => HeadBytesOf(game, default);

    private static long HeadBytesOf(GameSettings game, CancellationToken cancellationToken, bool allowParse = true) =>
        LoadTiers.For(game, cancellationToken, allowParse)?.Tier0Bytes is > 0 and long tier0 ? tier0 : HeadBytes;

    public long? LoadHeadBytes(GameSettings game) => LoadTiers.For(game)?.Tier0Bytes is > 0 and long tier0 ? tier0 : null;

    public long? PrewarmReadBytes(GameSettings game) => PrewarmReadBytes(game, partial: false);

    public long? PrewarmReadBytes(GameSettings game, bool partial) => ScheduleOps(game, true, trimLast: partial).Ops.Sum(o => o.Length);

    /// 관찰 출처가 있는 예열 범위의 바이트. 구형 목록에 표식이 없으면 전체 예열 예산을 관찰된 것으로 취급합니다.
    public static long? ObservedBytes(GameSettings game) => ObservedBytes(game, allowSourceRead: true);

    internal static long? ObservedBytes(GameSettings game, bool allowSourceRead)
    {
        try
        {
            List<TraceEvent> rows = LoadRows(game, true, out int warmOnlyStart, default, allowSourceRead);
            long? zoneBytes = ZoneBytes(game, true, default);
            long total = rows.Sum(r => r.Length);
            long budget = Budget(game, zoneBytes, total);
            if (!rows.Any(r => !r.Observed))
            {
                return budget;
            }

            List<TraceEvent> selected = budget < total ? TrimToBudget(game, rows, warmOnlyStart, budget, default, allowSourceRead, LoadRefillPlans.RankedRows(game)).Rows : rows;
            return selected.Where(r => r.Observed).Sum(r => r.Length);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException or PlanRejectedException)
        {
            return null;
        }
    }

    // 예산 추정 (WarmBytes·ObservedBytes) 이 읽는 입력의 (존재, 길이, 수정 시각): 목록의 입력 (PrewarmRun.InputStamp) 에 원시·boot 트레이스를 더함. 메타데이터 조회뿐이며 만들 수 없으면 null.
    // ZoneBytes·LoadRows·LoadSourceTraceRows·LoadTiers.For 의 입력이 바뀌면 여기도 고칠 것.
    // fromMemoryCaches: 출처를 메모리 캐시에서만 찾는 추정은 그 캐시의 세대도 입력이라 서명에 더함.
    internal static string? EstimateStamp(GameSettings game, bool fromMemoryCaches)
    {
        string? files = PrewarmRun.InputStamp(game);
        string? traces = PrewarmRun.Stamp(() => [AutoTracer.RawTracePath(game), AutoTracer.BootTracePath(game)]);
        if (files is null || traces is null)
        {
            return null;
        }

        string stamp = $"{files}|{traces}";
        return fromMemoryCaches ? $"{stamp}|{Volatile.Read(ref _sourceCacheGeneration)}:{LoadTiers.Generation}" : stamp;
    }

    /// 접근 순서 앞쪽 HeadBytesOf 만큼만 읽습니다 (스케줄러가 앞에 둔 부분과 같음).
    public void StreamHead(GameSettings game, CancellationToken stop) => StreamHead(game, stop, null);

    public void StreamHead(GameSettings game, CancellationToken stop, Action<long, long>? progress) => _ = Batches(Head(Ops(game, stop), HeadBytesOf(game, stop)), stop, progress, null);

    public void StreamHeadCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue) =>
        StreamHeadCoordinated(game, stop, progress, canIssue, null);

    public void StreamHeadCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue)
    {
        noteIssue?.Invoke("head schedule", 0, false);
        _ = Batches(Head(Ops(game, stop), HeadBytesOf(game, stop)), stop, progress, canIssue, noteIssue);
    }

    /// 예열이 끝난 뒤 버퍼드로 한 번 더 읽는 앞쪽 양: 스탠바이 목록에서 접근 순서 앞부분이 먼저 밀려나지 않게 최신으로 만듭니다.
    public const long RefreshBytes = 64L << 20;

    /// 게임 시작과 함께 도는 동시 스트림: 멈추지 않고 끝까지 (묶음 경로는 예열과 같음).
    public StreamStats Stream(GameSettings game) => Batches(Ops(game), CancellationToken.None, null, null).Stats;

    /// 게임 시작 스트림은 시작 예열과 겹치지 않게 갱신 읽기를 생략하고, 서비스 취소를 묶음 읽기에 전달합니다.
    public StreamStats Stream(GameSettings game, CancellationToken stop) => Batches(Ops(game, stop), stop, null, null).Stats;

    /// 예열용: 64 MiB 묶음 (FolderWarm.Read) 마다 stop 을 보고 진행을 알립니다. 끝까지 읽었으면 앞쪽 RefreshBytes 를 버퍼드로 한 번 더 읽습니다.
    public (StreamStats Stats, bool Complete) Stream(GameSettings game, CancellationToken stop, Action<long, long>? progress)
    {
        List<ReadOp> ops = Ops(game, stop);
        (StreamStats Stats, bool Complete) r = Batches(ops, stop, progress, null);
        if (r.Complete)
        {
            StreamStats refresh = Refresh(ops, stop);
            if (stop.IsCancellationRequested || refresh.Aborted)
            {
                return (r.Stats, false);
            }
        }

        return r;
    }

    public (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue)
    {
        return StreamCoordinated(game, stop, progress, canIssue, null);
    }

    public (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
        StreamCoordinated(game, stop, progress, canIssue, noteIssue, null);

    public (StreamStats Stats, bool Complete) StreamCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit)
    {
        noteIssue?.Invoke("stream schedule", 0, false);
        List<ReadOp> ops = Ops(game, stop);
        (StreamStats Stats, bool Complete) r = Batches(ops, stop, progress, canIssue, noteIssue, admit: admit);
        return r.Complete && !canIssue() ? (r.Stats with { Aborted = true }, false) : r;
    }

    /// 예열 전용 범위에 작은 논리 틈을 예산 안에서 더해 읽습니다. 시작 스트림·표본·고정은 Ops 의 원래 범위를 씁니다.
    public (StreamStats Stats, bool Complete) StreamPrewarm(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes) =>
        StreamPrewarm(game, stop, progress, maxBytes, 0);

    public (StreamStats Stats, bool Complete) StreamPrewarm(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes)
        => StreamPrewarmCore(game, stop, progress, maxBytes, skipBytes, null, true);

    public (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue)
        => StreamPrewarmCore(game, stop, progress, maxBytes, skipBytes, canIssue, true);

    public (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue, bool allowReorder)
        => StreamPrewarmCore(game, stop, progress, maxBytes, skipBytes, canIssue, allowReorder, null);

    public (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue, bool allowReorder, Action<string, long, bool>? noteIssue)
        => StreamPrewarmCore(game, stop, progress, maxBytes, skipBytes, canIssue, allowReorder, noteIssue);

    public (StreamStats Stats, bool Complete) StreamPrewarmCoordinated(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool> canIssue, bool allowReorder, Action<string, long, bool>? noteIssue,
        Action<IReadOnlyList<ReadOp>>? afterBatch)
        => StreamPrewarmCore(game, stop, progress, maxBytes, skipBytes, canIssue, allowReorder, noteIssue, afterBatch);

    private (StreamStats Stats, bool Complete) StreamPrewarmCore(GameSettings game, CancellationToken stop, Action<long, long>? progress, long maxBytes, long skipBytes, Func<bool>? canIssue, bool allowReorder, Action<string, long, bool>? noteIssue = null,
        Action<IReadOnlyList<ReadOp>>? afterBatch = null)
    {
        List<ReadOp> all;
        long gapBytes;
        bool fitsBudget;
        try
        {
            (all, gapBytes, fitsBudget) = PrewarmOps(game, maxBytes, stop);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return (new StreamStats(0, 0, 0, 0, Aborted: true), false);
        }
        _reordered[game.Name] = false;
        if (!fitsBudget || stop.IsCancellationRequested)
        {
            return (new StreamStats(0, 0, 0, 0, Aborted: true), false);
        }

        List<ReadOp> stream = all;
        if (allowReorder && maxBytes > 0 && skipBytes == 0 && !game.MaxStreamSet && Reorder is { } reorder)
        {
            try
            {
                using var orbitTimer = PrewarmRun.Time(PrewarmPhase.Orbit);
                List<ReadOp> candidate = reorder(game, all, stop);
                if (candidate is not null && !ReferenceEquals(candidate, all))
                {
                    stream = candidate;
                    _reordered[game.Name] = true;
                }
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                stream = all;
            }

            if (stop.IsCancellationRequested)
            {
                return (new StreamStats(0, 0, 0, 0, Aborted: true), false); // 결정 중 게임이 시작되면 읽기를 내지 않음
            }
        }

        List<ReadOp> ops = skipBytes > 0 ? Tail(stream, skipBytes) : stream; // 갱신 읽기 (Refresh) 는 원래 목록 앞쪽을 씁니다

        progress?.Invoke(0, ops.Sum(op => op.Length));
        if (stop.IsCancellationRequested)
        {
            return (new StreamStats(0, 0, 0, 0, Aborted: true), false);
        }

        using var streamTimer = PrewarmRun.Time(PrewarmPhase.Stream);
        (StreamStats Stats, bool Complete) r = Batches(ops, stop, progress, canIssue, noteIssue, afterBatch);
        if (r.Stats.Bytes > 0)
        {
            LoadRefillPlans.CommitRanked(game); // 실제로 읽은 선택만 마지막 예열의 선택으로 기억 (건너뛰거나 읽기 전에 취소된 회는 이전 기억 유지)
        }

        if (r.Complete)
        {
            if (stop.IsCancellationRequested || (canIssue is not null && !canIssue()))
            {
                return (r.Stats with { Aborted = true, GapBytes = gapBytes }, false);
            }

            StreamStats refresh = Refresh(all, stop, noteIssue);
            if (stop.IsCancellationRequested || refresh.Aborted || (canIssue is not null && !canIssue()))
            {
                return (r.Stats with { Aborted = true, GapBytes = gapBytes, RefreshBytes = refresh.Bytes, RefreshSeconds = refresh.Seconds }, false);
            }

            return (r.Stats with { Aborted = r.Stats.Aborted, GapBytes = gapBytes, RefreshBytes = refresh.Bytes, RefreshSeconds = refresh.Seconds }, r.Complete);
        }

        bool complete = r.Complete && !stop.IsCancellationRequested;
        return (r.Stats with { Aborted = r.Stats.Aborted || !complete, GapBytes = gapBytes }, complete);
    }

    internal static StreamStats Refresh(IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<string, long, bool>? noteIssue = null)
    {
        if (stop.IsCancellationRequested)
        {
            return new StreamStats(0, 0, 0, 0, Aborted: true);
        }

        List<ReadOp> refresh = Head(ops, RefreshBytes);
        noteIssue?.Invoke("refresh", refresh.Sum(o => o.Length), true);
        return ZoneStreamer.Run(refresh, StreamMethod.Read, ct: stop);
    }

    /// 묶음 하나를 내기 직전에 noteIssue 로 알리는 단계 이름 (GameDispatcher 가 이 이름으로 묶음 수와 요청 바이트를 셈).
    internal const string BatchStage = "stream batch";

    private static (StreamStats Stats, bool Complete) Batches(List<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool>? canIssue, Action<string, long, bool>? noteIssue = null, Action<IReadOnlyList<ReadOp>>? afterBatch = null, Func<long, bool>? admit = null)
    {
        long total = ops.Sum(o => o.Length);
        long done = 0;
        (StreamStats Stats, bool Complete) result = FolderWarm.Read(ops, stop, batch =>
        {
            long bytes = batch.Sum(op => op.Length);
            // admit 는 canIssue 를 포함하며 이 묶음의 크기로 기다릴 수 있음 (종료 확인은 아래처럼 canIssue 만)
            if (stop.IsCancellationRequested || (canIssue is not null && !(admit?.Invoke(bytes) ?? canIssue())) || (admit is not null && stop.IsCancellationRequested)) // 기다리는 사이 취소·대여 회수가 됐으면 요청으로 세지 않음 (stop 은 대여의 취소를 포함)
            {
                return new StreamStats(0, 0, 0, 0, Aborted: true, RequestedBytes: bytes);
            }

            noteIssue?.Invoke(BatchStage, bytes, true);
            StreamStats s = ZoneStreamer.Run(batch, StreamMethod.Pvm, ct: stop, noteIssue: noteIssue);
            done += s.Bytes;
            progress?.Invoke(done, total);
            afterBatch?.Invoke(batch); // 진행 알림 (묶음 점검) 뒤에 부름: 점검이 스트림을 멈췄으면 호출부가 만지지 않음
            return s;
        });
        return stop.IsCancellationRequested || (canIssue is not null && !canIssue())
            ? (result.Stats with { Aborted = true }, false)
            : result;
    }

    /// 순서 목록의 앞에서 bytes 만큼 (마지막 op 는 잘라서).
    public static List<ReadOp> Head(IReadOnlyList<ReadOp> ops, long bytes)
    {
        var head = new List<ReadOp>();
        long left = bytes;
        foreach (ReadOp op in ops)
        {
            if (left <= 0)
            {
                break;
            }

            head.Add(op.Length <= left ? op : new ReadOp(op.Path, op.Offset, left));
            left -= op.Length;
        }

        return head;
    }

    /// 순서 목록에서 앞의 bytes 를 뺀 나머지 (걸친 op 는 잘라서).
    public static List<ReadOp> Tail(IReadOnlyList<ReadOp> ops, long bytes)
    {
        var tail = new List<ReadOp>();
        long skip = Math.Max(0, bytes);
        foreach (ReadOp op in ops)
        {
            if (skip >= op.Length)
            {
                skip -= op.Length;
                continue;
            }

            tail.Add(skip > 0 ? new ReadOp(op.Path, op.Offset + skip, op.Length - skip) : op);
            skip = 0;
        }

        return tail;
    }

    /// 게임의 선읽기 순서 목록 (허용 루트 검사 포함). 스트림·식음 확인·고정이 같은 목록을 씁니다.
    public static List<ReadOp> Ops(GameSettings game, CancellationToken cancellationToken = default)
    {
        return ScheduleOps(game, false, cancellationToken: cancellationToken).Ops;
    }

    /// 제품 예열이 읽을 원래 순서 목록입니다.
    public static List<ReadOp> IncumbentPrewarmOps(GameSettings game, long maxBytes, CancellationToken cancellationToken = default) => PrewarmOps(game, maxBytes, cancellationToken).Ops;

    /// 예열 스트림에만 틈을 더하고, 남은 예산이 없으면 원래 범위만 유지합니다.
    /// 원래 범위는 존 예산으로 이미 골라졌고, totalBudgetBytes (유효 존 상한·스트림 상한·가용 RAM 중 작은 값) 에서 그 범위를 뺀 나머지만 틈에 씁니다.
    /// 예열 한 회 (PrewarmRun) 안에서는 같은 (게임, 예산) 의 목록을 한 번만 계산합니다.
    internal static (List<ReadOp> Ops, long GapBytes, bool FitsBudget) PrewarmOps(GameSettings game, long totalBudgetBytes, CancellationToken cancellationToken = default) =>
        PrewarmRun.Plan(game, totalBudgetBytes, cancellationToken, () => BuildPrewarmOps(game, totalBudgetBytes, cancellationToken));

    private static (List<ReadOp> Ops, long GapBytes, bool FitsBudget) BuildPrewarmOps(GameSettings game, long totalBudgetBytes, CancellationToken cancellationToken)
    {
        using ClusterScope clusters = ClusterScope.Begin(); // 두 번의 스케줄이 같은 볼륨의 클러스터 크기를 한 번만 물음
        cancellationToken.ThrowIfCancellationRequested();
        (List<ReadOp> original, _, long frontBytes) = ScheduleOps(game, true, trimLast: totalBudgetBytes == 0, cancellationToken: cancellationToken);
        (List<ReadOp> expanded, long gapBytes, bool fitsBudget) = FillPrewarmGaps(original, PhaseMark?.Invoke(game) is not null ? 0 : Math.Max(0, totalBudgetBytes), p => // 구간별 집합은 정밀한 목록이라 틈을 메워 집합 밖의 블록을 더 읽지 않음
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(p))
            {
                return 0;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new FileInfo(p).Length;
        }, cancellationToken);
        if (!fitsBudget || gapBytes == 0)
        {
            return (expanded, gapBytes, fitsBudget);
        }

        (List<ReadOp> ordered, _) = Scheduler.Schedule(expanded.Select(o => new ReadRange(o.Path, o.Offset, o.Length)), "physical", null, 0,
            FileLayout.Get, p =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(p))
                {
                    return 0;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new FileInfo(p).Length;
            }, fullFileRatio: 2, headBytes: HeadBytesOf(game, cancellationToken) + frontBytes, cancellationToken: cancellationToken);
        return (ordered, gapBytes, true);
    }

    /// 작은 논리 틈을 모두 더했을 때 예산을 넘으면 256 KiB 미만만 다시 시도하고, 그것도 넘으면 원래 범위를 반환합니다.
    internal static (List<ReadOp> Ops, long GapBytes, bool FitsBudget) FillPrewarmGaps(
        IReadOnlyList<ReadOp> ops, long totalBudgetBytes, Func<string, long> fileSize, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<ReadOp> original = [.. ops];
        long baseBytes = 0;
        foreach (ReadOp op in original)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (op.Length > long.MaxValue - baseBytes)
            {
                return (original, 0, false);
            }

            baseBytes += op.Length;
        }

        if (totalBudgetBytes < baseBytes)
        {
            return (original, 0, true);
        }

        var candidates = new List<(int Index, long Bytes)>();
        foreach (var group in original.Select((op, index) => (op, index)).GroupBy(x => x.op.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            long size;
            try
            {
                size = fileSize(group.Key);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            var sorted = group.OrderBy(x => x.op.Offset).ToList();
            if (size <= 0 || sorted.Any(x => x.op.Offset < 0 || x.op.Length <= 0 || x.op.Offset > size - x.op.Length))
            {
                continue;
            }

            long end = sorted[0].op.Offset + sorted[0].op.Length;
            for (int i = 1; i < sorted.Count; i++)
            {
                (ReadOp next, int index) = sorted[i];
                long nextEnd = next.Offset + next.Length;
                if (next.Offset > end)
                {
                    long gap = next.Offset - end;
                    if (gap < Scheduler.Mib && end <= size && nextEnd <= size)
                    {
                        candidates.Add((index, gap));
                    }
                }

                end = Math.Max(end, nextEnd);
            }
        }

        long remaining = totalBudgetBytes - baseBytes;
        List<(int Index, long Bytes)> selected = Fits(candidates, remaining)
            ? candidates
            : candidates.Where(x => x.Bytes < Scheduler.Mib / 4).ToList();
        if (!Fits(selected, remaining))
        {
            selected = [];
        }

        if (selected.Count == 0)
        {
            return (original, 0, true);
        }

        HashSet<int> bridge = selected.Select(x => x.Index).ToHashSet();
        var expanded = new List<(int Index, ReadOp Op)>();
        foreach (var group in original.Select((op, index) => (op, index)).GroupBy(x => x.op.Path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sorted = group.OrderBy(x => x.op.Offset).ToList();
            ReadOp current = sorted[0].op;
            int firstIndex = sorted[0].index;
            long end = current.Offset + current.Length;
            foreach ((ReadOp next, int index) in sorted.Skip(1))
            {
                long nextEnd = next.Offset + next.Length;
                long gap = next.Offset - end;
                if (gap < 0)
                {
                    end = Math.Max(end, nextEnd);
                }
                else if (gap > 0 && bridge.Contains(index))
                {
                    end = Math.Max(end, nextEnd);
                }
                else
                {
                    expanded.Add((firstIndex, new ReadOp(current.Path, current.Offset, end - current.Offset)));
                    current = next;
                    firstIndex = index;
                    end = nextEnd;
                }
            }

            expanded.Add((firstIndex, new ReadOp(current.Path, current.Offset, end - current.Offset)));
        }

        return (expanded.OrderBy(x => x.Index).Select(x => x.Op).ToList(), selected.Sum(x => x.Bytes), true);
    }

    private static bool Fits(IReadOnlyList<(int Index, long Bytes)> gaps, long budget)
    {
        long total = 0;
        foreach ((_, long bytes) in gaps)
        {
            if (bytes > budget - total)
            {
                return false;
            }

            total += bytes;
        }

        return true;
    }

    // 선읽기 목록의 범위. withWarmOnly 이면 예열 전용 옆 파일 (가변 파일 범위) 도 합칩니다.
    internal static List<TraceEvent> LoadRows(GameSettings game, bool withWarmOnly, CancellationToken cancellationToken = default, bool allowSourceRead = true) =>
        LoadRows(game, withWarmOnly, out _, cancellationToken, allowSourceRead);

    // warmOnlyStart: 반환 목록에서 예열 전용 행이 시작하는 위치 (없으면 행 수).
    // 예산 추정 한 번 (ParseScope) 안에서는 같은 인자의 결과를 한 번만 만듭니다 (호출마다 사본).
    // restoreSources: false 면 출처 복원 (관찰 여부로 행을 쪼갬) 을 건너뜀: 길이 합만 쓰는 호출용 (복원은 행을 쪼갤 뿐 길이 합·경로·덧붙임 표시는 그대로)
    private static List<TraceEvent> LoadRows(GameSettings game, bool withWarmOnly, out int warmOnlyStart, CancellationToken cancellationToken, bool allowSourceRead, bool restoreSources = true)
    {
        // 열쇠: 입력 파일의 길이·수정 시각과 원시 트레이스 경로 (같은 트레이스를 쓰는 두 게임도 출처 복원 입력이 다르면 나누지 않고, 범위 안에서 파일이 바뀌면 낡은 행을 쓰지 않음)
        (List<TraceEvent> rows, warmOnlyStart) = ParseScope.Loaded(() => RowsKey(game, withWarmOnly, allowSourceRead, restoreSources), () =>
        {
            List<TraceEvent> built = BuildRows(game, withWarmOnly, out int start, cancellationToken, allowSourceRead, restoreSources);
            return (built, start);
        });
        return rows;
    }

    internal static string RowsKey(GameSettings game, bool withWarmOnly, bool allowSourceRead, bool restoreSources = true)
    {
        string raw = AutoTracer.RawTracePath(game);
        string boot = AutoTracer.BootTracePath(game);
        return $"{game.Trace}|{game.OriginRoot}|{withWarmOnly}|{allowSourceRead}|{restoreSources}|{raw}|{boot}|{FileMark(game.Trace)}|{FileMark(PlanOutput.WarmOnlyPath(game.Trace))}|{FileMark(raw)}|{FileMark(boot)}|{(withWarmOnly ? PhaseMark?.Invoke(game) : null)}";
    }

    // 파일의 길이와 수정 시각 (없으면 "-"), 조회에 실패하면 어느 것과도 같지 않은 값 (그 호출은 재사용하지 않음).
    private static string FileMark(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "?" + Guid.NewGuid().ToString("N");
        }
    }

    // 같은 경로를 트레이스·예열 전용 옆 파일이 각각 풀지 않도록, 이 한 번의 계산 안에서만 기억하는 함수 (호출 사이에는 남지 않음)
    internal static Func<string, T> MemoByPath<T>(Func<string, T> compute)
    {
        var known = new Dictionary<string, T>(StringComparer.Ordinal);
        return path =>
        {
            if (!known.TryGetValue(path, out T? value))
            {
                known[path] = value = compute(path);
            }

            return value;
        };
    }

    private static List<TraceEvent> BuildRows(GameSettings game, bool withWarmOnly, out int warmOnlyStart, CancellationToken cancellationToken, bool allowSourceRead, bool restoreSources = true)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (withWarmOnly && PhaseMark?.Invoke(game) is not null && PhaseRows?.Invoke(game) is { } phaseRows)
        {
            warmOnlyStart = phaseRows.Count;
            return [.. phaseRows]; // 구간별 집합: 핫 집합 대신 구간 순서대로 이은 목록 (모두 관찰된 행)
        }

        Func<string, long?> size = p =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(p))
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new FileInfo(p).Length;
        };
        Func<string, string?> resolve = MemoByPath(RealPaths.Resolve); // 경로 풀기만 기억 (크기는 매번 조회: 계산 중 길이가 바뀌어도 낡은 값이 정적 캐시에 남지 않게)
        List<TraceEvent> rows = ParseScope.Ranges(() => $"{game.Trace}|{game.OriginRoot}|{FileMark(game.Trace)}", () => TraceLoader.LoadRanges(game.Trace, game.OriginRoot, resolve, size, cancellationToken)); // 출처 복원 방식이 달라도 파일은 한 번만 풂
        IReadOnlyList<TraceEvent>? sourceRows = null;
        if (restoreSources && NeedsSourceRestore(rows))
        {
            sourceRows = LoadSourceTraceRows(game, size, cancellationToken, allowSourceRead);
            if (sourceRows is not null)
            {
                rows = RestoreObservedSources(rows, sourceRows);
            }
        }

        warmOnlyStart = rows.Count;
        string side = PlanOutput.WarmOnlyPath(game.Trace);
        cancellationToken.ThrowIfCancellationRequested();
        if (withWarmOnly && File.Exists(side))
        {
            List<TraceEvent> warmOnly = ParseScope.Ranges(() => $"{side}|{game.OriginRoot}|{FileMark(side)}", () => TraceLoader.LoadRanges(side, game.OriginRoot, resolve, size, cancellationToken));
            if (restoreSources && NeedsSourceRestore(warmOnly))
            {
                sourceRows ??= LoadSourceTraceRows(game, size, cancellationToken, allowSourceRead);
                if (sourceRows is not null)
                {
                    warmOnly = RestoreObservedSources(warmOnly, sourceRows);
                }
            }

            rows.AddRange(warmOnly);
        }

        return rows;
    }

    private static bool NeedsSourceRestore(IReadOnlyList<TraceEvent> rows) => !rows.Any(r => !r.Observed || r.RangeGroup is not null);

    private static IReadOnlyList<TraceEvent>? LoadSourceTraceRows(GameSettings game, Func<string, long?> size, CancellationToken cancellationToken, bool allowSourceRead)
    {
        if (!allowSourceRead)
        {
            lock (TraceSourceCacheLock) // 파일 접근 없이 캐시에서만 찾음 (게임 실행 중·시작 직후 경로)
            {
                foreach (string candidate in new[] { AutoTracer.RawTracePath(game), AutoTracer.BootTracePath(game) })
                {
                    if (TraceSourceCache.TryGetValue(candidate + "|" + game.OriginRoot, out TraceSourceCacheEntry? hit))
                    {
                        return hit.Rows;
                    }
                }
            }

            return null;
        }

        string? path = AutoTracer.PlanTracePath(game, File.Exists);
        if (path is null)
        {
            return null;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return null;
            }

            long length = info.Length;
            long written = info.LastWriteTimeUtc.Ticks;
            string key = path + "|" + game.OriginRoot;
            lock (TraceSourceCacheLock)
            {
                if (TraceSourceCache.TryGetValue(key, out TraceSourceCacheEntry? cached)
                    && cached.Length == length && cached.LastWriteTicks == written)
                {
                    return cached.Rows;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            SourceTraceParses.AddOrUpdate(path, 1, (_, n) => n + 1);
            List<TraceEvent> rows = TraceLoader.LoadRanges(path, game.OriginRoot, RealPaths.Resolve, size, cancellationToken);
            lock (TraceSourceCacheLock)
            {
                TraceSourceCache[key] = new TraceSourceCacheEntry(length, written, rows);
                _ = Interlocked.Increment(ref _sourceCacheGeneration);
            }

            return rows;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException or PlanRejectedException)
        {
            return null;
        }
    }

    private static List<TraceEvent> RestoreObservedSources(IReadOnlyList<TraceEvent> rows, IReadOnlyList<TraceEvent> sourceRows)
    {
        var source = new Dictionary<string, List<(long Start, long End)>>(StringComparer.OrdinalIgnoreCase);
        foreach (IGrouping<string, TraceEvent> pathRows in sourceRows.Where(r => r.Length > 0).GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase))
        {
            var merged = new List<(long Start, long End)>();
            foreach (TraceEvent row in pathRows.OrderBy(r => r.Offset))
            {
                long end = row.Offset + row.Length;
                if (merged.Count > 0 && row.Offset <= merged[^1].End)
                {
                    merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, end));
                }
                else
                {
                    merged.Add((row.Offset, end));
                }
            }

            source[pathRows.Key] = merged;
        }

        var restored = new List<TraceEvent>(rows.Count);
        long group = 0;
        foreach (TraceEvent row in rows)
        {
            long end = row.Offset + row.Length;
            var pieces = new List<TraceEvent>();
            long at = row.Offset;
            if (source.TryGetValue(row.Path, out List<(long Start, long End)>? ranges))
            {
                foreach ((long start, long rangeEnd) in ranges)
                {
                    if (rangeEnd <= at)
                    {
                        continue;
                    }

                    if (start >= end)
                    {
                        break;
                    }

                    if (start > at)
                    {
                        long gapEnd = Math.Min(end, start);
                        pieces.Add(row with { Offset = at, Length = gapEnd - at, Observed = false });
                        at = gapEnd;
                    }

                    long observedEnd = Math.Min(end, rangeEnd);
                    if (observedEnd > at)
                    {
                        pieces.Add(row with { Offset = at, Length = observedEnd - at, Observed = true });
                        at = observedEnd;
                    }

                    if (at >= end)
                    {
                        break;
                    }
                }
            }

            if (at < end)
            {
                pieces.Add(row with { Offset = at, Length = end - at, Observed = false });
            }

            if (pieces.Count == 1)
            {
                restored.Add(pieces[0]);
            }
            else if (pieces.Count > 1)
            {
                long rangeGroup = group++;
                restored.AddRange(pieces.Select(piece => piece with { RangeGroup = rangeGroup }));
            }
        }

        return restored;
    }

    // 전체가 들어가면 원래 순서를 유지하고, 잘라야 하면 아래 우선순위로 예산에 남깁니다. 마지막 범위는 경계에서 자릅니다.
    // 우선순위 = 내보내는 순서: (가) 게임이 쓰는 파일 (예열 전용, 덧붙임 아님) 의 실행 앞부분 (frontMs 전에 처음 읽힌) 관찰 행, (나) 선읽기 관찰 행, (다) 나머지 예열 전용 관찰 행 (t_ms 순, t_ms 없는 옛 행은 맨 뒤), (라) 추측 행.
    // 덧붙임 행 (Overflow) 은 t_ms 가 앞부분이어도 (다) 에만 들어, 메모리가 남을 때만 읽힙니다. rows[warmOnlyStart..] 가 예열 전용 행입니다.
    // frontBytes: 남긴 (가) 의 바이트 (스케줄러가 접근 순서로 먼저 읽는 앞부분에 더해야 하는 양). 전체가 들어가면 순서를 바꾸지 않으므로 0.
    // ranked: 플레이 전체 기록의 블록 순위 목록 (없으면 null → 위 순서 그대로). 있으면 (가) 와 선읽기 행의 앞 tier0Bytes (tier0) 다음, 나머지 선읽기 행 앞에 순위 행을 둡니다 (PlayRanking.Order).
    // noteRanked: 순위 행에서 담은 바이트를 알림 (순위 목록이 있을 때만).
    internal static List<TraceEvent> SelectToBudget(IReadOnlyList<TraceEvent> rows, long budget, int warmOnlyStart, long frontMs, out long frontBytes, IReadOnlyList<TraceEvent>? ranked = null, long tier0Bytes = 0,
        Action<long>? noteRanked = null)
    {
        frontBytes = 0;
        if (rows.Sum(r => r.Length) <= budget)
        {
            return [.. rows];
        }

        List<TraceEvent> front = [];
        List<TraceEvent> observed = [];
        List<TraceEvent> warmOnly = [];
        List<TraceEvent> guess = [];
        for (int i = 0; i < rows.Count; i++)
        {
            TraceEvent r = rows[i];
            List<TraceEvent> tier = !r.Observed ? guess : i < warmOnlyStart ? observed : !r.Overflow && r.TMs < frontMs ? front : warmOnly;
            tier.Add(r);
        }

        var kept = new List<TraceEvent>();
        long used = 0;
        List<TraceEvent> sorted;
        int rankedFrom = 0;
        int rankedTo = 0;
        if (ranked is { Count: > 0 })
        {
            (sorted, rankedFrom, rankedTo) = PlayRanking.Order(front, observed, warmOnly.OrderBy(w => w.TMs ?? long.MaxValue), guess, ranked, tier0Bytes);
        }
        else
        {
            sorted = [.. front, .. observed, .. warmOnly.OrderBy(w => w.TMs ?? long.MaxValue), .. guess];
        }

        long rankedUsed = 0;
        for (int i = 0; i < sorted.Count; i++)
        {
            TraceEvent r = sorted[i];
            long take = Math.Min(r.Length, budget - used);
            if (take <= 0)
            {
                break;
            }

            kept.Add(take == r.Length ? r : r with { Length = take });
            used += take;
            rankedUsed += i >= rankedFrom && i < rankedTo ? take : 0;
            if (take < r.Length)
            {
                break;
            }
        }

        if (ranked is { Count: > 0 })
        {
            noteRanked?.Invoke(rankedUsed);
        }

        frontBytes = Math.Min(front.Sum(r => r.Length), used);
        return kept;
    }

    // 실행 앞부분의 끝 (ms): 로딩 경계를 알면 그 시각, 모르면 120 초. allowParse 가 거짓이면 이미 캐시에 있는 경계만 봅니다 (게임 실행 중 경로에서 원시 트레이스를 파싱하지 않음).
    private static long FrontMs(GameSettings game, CancellationToken cancellationToken, bool allowParse) =>
        LoadTiers.For(game, cancellationToken, allowParse)?.BoundaryMs is > 0 and long ms ? ms : DefaultFrontMs;

    private const long DefaultFrontMs = 120_000;

    // ranked: 블록 순위 행 (게임이 끝난 뒤 만들어 둔 파일만 읽음, 없으면 null → 순위 없이 지금 순서).
    private static (List<TraceEvent> Rows, long FrontBytes) TrimToBudget(GameSettings game, IReadOnlyList<TraceEvent> rows, int warmOnlyStart, long budget, CancellationToken cancellationToken, bool allowParse,
        List<TraceEvent>? ranked)
    {
        List<TraceEvent> kept = SelectToBudget(rows, budget, warmOnlyStart, warmOnlyStart < rows.Count ? FrontMs(game, cancellationToken, allowParse) : 0, out long frontBytes,
            ranked, ranked is null ? 0 : HeadBytesOf(game, cancellationToken, allowParse), PrewarmRun.NoteRankedBytes);
        return (kept, frontBytes);
    }

    internal static List<TraceEvent> CoalesceRangeGroups(IReadOnlyList<TraceEvent> rows)
    {
        var result = new List<TraceEvent>(rows.Count);
        foreach (TraceEvent row in rows)
        {
            if (row.RangeGroup is { } group && result.Count > 0)
            {
                TraceEvent previous = result[^1];
                if (previous.RangeGroup == group
                    && string.Equals(previous.Path, row.Path, StringComparison.OrdinalIgnoreCase)
                    && previous.Offset + previous.Length == row.Offset)
                {
                    result[^1] = previous with { Length = previous.Length + row.Length };
                    continue;
                }
            }

            result.Add(row);
        }

        return result;
    }

    private static (List<ReadOp> Ops, long BudgetBytes, long FrontBytes) ScheduleOps(GameSettings game, bool withWarmOnly, bool trimLast = false, CancellationToken cancellationToken = default)
    {
        using ClusterScope clusters = ClusterScope.Begin(); // 이 계산 안에서 같은 볼륨의 클러스터 크기는 한 번만 물음
        cancellationToken.ThrowIfCancellationRequested();
        if (!PlanGuards.Inside(game.OriginRoot, game.AllowedRoots, RealPaths.Real))
        {
            throw new PlanRejectedException("origin_root resolves outside allowed roots");
        }

        List<TraceEvent> rows = LoadRows(game, withWarmOnly, out int warmOnlyStart, cancellationToken, allowSourceRead: false); // 게임 시작 경로에서도 불리므로 원시 트레이스는 읽지 않고 캐시만 씀 (캐시는 예열 쪽 ObservedBytes 가 채움)
        cancellationToken.ThrowIfCancellationRequested();
        long total = rows.Sum(r => r.Length);
        // 예열 목록의 예산은 배정·표시가 쓰는 목록 기준 (Warm): 잔여 계획의 task 합계를 예산으로 쓰면 스케줄러의 파일 전체 승격이 배정량을 넘어 목록을 다 읽고도 부분 예열로 남음
        long budget = Budget(game, ZoneBytes(game, withWarmOnly, cancellationToken, withWarmOnly ? ZoneView.Warm : ZoneView.Budget), total);
        long frontBytes = 0;
        if (budget < total)
        {
            // 순위 목록이 있으면 스트림 (trimLast 아님) 과 사다리·만지기·유지 목록 (trimLast) 이 같은 선택 규칙을 써서 같은 범위 집합을 고름. 없으면 이전과 같이 trimLast 일 때만 자름.
            List<TraceEvent>? ranked = withWarmOnly && PhaseMark?.Invoke(game) is null ? LoadRefillPlans.RankedRows(game, cancellationToken) : null; // 구간별 집합이 목록이면 순위 목록이 집합 밖의 블록을 끼워 넣지 않음
            if (trimLast || ranked is not null)
            {
                (rows, frontBytes) = TrimToBudget(game, rows, warmOnlyStart, budget, cancellationToken, allowParse: true, ranked);
            }
        }

        IEnumerable<ReadRange> ranges = CoalesceRangeGroups(rows).Select(r => new ReadRange(r.Path, r.Offset, r.Length));
        (List<ReadOp> ops, _) = Scheduler.Schedule(ranges, "physical", budget, 0,
            FileLayout.Get, p =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return new FileInfo(p).Length;
            }, fullFileRatio: withWarmOnly && PhaseMark?.Invoke(game) is not null ? 2 : 0.3, // 구간별 집합은 정밀한 범위라 파일 일부가 30% 를 넘어도 통째로 키우지 않음
            headBytes: HeadBytesOf(game, cancellationToken) + frontBytes, cancellationToken: cancellationToken); // 앞부분 가변 범위 (목록 맨 앞) 도 접근 순서로 먼저 읽음
        return (SparseWarmExclusion.Without(game, UnbufferedFiles.Without(game, ops)), budget, frontBytes); // 캐시 없이만 읽히는 파일은 예열·스트림·고정 목록에서 뺌 (예산 창은 그대로라 빠진 만큼 메모리가 남음), 스파스 표시가 있는 게임 사본은 스파스 구간도 뺌
    }

    /// 고정할 파일: 선읽기 목록의 파일 중 허용 루트 안인 것 (읽기 전용으로만 쓰임). 매핑 총합이 capBytes 를 넘기 전의 앞쪽 파일만.
    public static IReadOnlyList<string> PinPaths(GameSettings game, long capBytes = long.MaxValue)
    {
        IReadOnlyDictionary<string, string> marked = AutoTracer.ReadVolatile(AutoTracer.VolatilePath(game));
        return WithinCap(Ops(game).Select(o => o.Path).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => !IsVolatilePath(p, marked) && PlanGuards.Inside(p, game.AllowedRoots, RealPaths.Real)),
            capBytes, p => File.Exists(p) ? new FileInfo(p).Length : 0);
    }

    private static bool IsVolatilePath(string path, IReadOnlyDictionary<string, string> marked) =>
        VolatileFiles.NameReason(path) is not null || marked.ContainsKey(path);

    /// 총 매핑 상한: 존 크기 (알면), 물리 RAM 의 1/4, 가용 RAM 에서 min_free_ram_mib 를 뺀 값 중 가장 작은 것.
    public static long PinCapBytes(long? zoneBytes, long physicalRamBytes, long availableRamMib, int minFreeRamMib) =>
        Math.Min(Math.Min(zoneBytes is > 0 ? zoneBytes.Value : long.MaxValue, physicalRamBytes / 4), Math.Max(0, availableRamMib - minFreeRamMib) << 20);

    /// 앞에서부터 크기를 더하다가 다음 파일이 상한을 넘기면 거기서 멈춥니다.
    public static IReadOnlyList<string> WithinCap(IEnumerable<string> paths, long capBytes, Func<string, long> size)
    {
        var kept = new List<string>();
        long total = 0;
        foreach (string p in paths)
        {
            long len = size(p);
            if (total + len > capBytes)
            {
                break;
            }

            total += len;
            kept.Add(p);
        }

        return kept;
    }

    /// 부분 예열이 읽은 목록 (예열 전용 범위 포함, 상한에 맞춰 마지막 범위를 자른 것): 재예열 표본은 여기서만 고릅니다.
    internal static List<(string Path, long Offset, int Bytes)> PartialProbeSamples(GameSettings game, int round = 0, bool reuse = false) =>
        CacheProbe.PickSamples(ProbeOps(game, reuse), round: round);

    // 표본을 고르는 잘라낸 목록. 만드는 데 계획 해석과 파일마다 물리 배치 조회로 1~2초 (12만 행) 가 드는데, reuse 면 아래 조건이 모두 같은 동안만 점검 사이에 재사용합니다.
    // 입력 파일 서명, 게임 설정, 목록에 든 모든 파일의 (존재, 길이, 수정 시각), 기한 (ProbeOpsMaxAge), 무효화 세대 (새 예열 회·재배치 시작과 끝·게임 삭제). 하나라도 다르거나 확인할 수 없으면 새로 만듭니다.
    // 읽을 파일 범위의 집합은 입력과 파일 크기로만 정해지고 물리 배치는 그 순서만 바꾸므로, 배치 변화 (조각 모음 포함) 로는 표본이 읽은 앞부분 밖에서 고르지 않습니다. 이어 읽기 판정은 순서에 의존하므로 재사용하지 않습니다 (ProbeScheduledHead).
    private static List<ReadOp> ProbeOps(GameSettings game, bool reuse)
    {
        if (!reuse)
        {
            return ScheduleOps(game, true, trimLast: true).Ops;
        }

        string? stamp = PrewarmRun.InputStamp(game); // 목록을 만들기 전에 떠서 만드는 도중 바뀐 입력도 걸림
        long generation = ProbeOpsGeneration(game.Name); // 만드는 동안 이 게임의 무효화가 일어났으면 결과를 저장하지 않음
        long now = ProbeOpsClock();
        ProbeOpsEntry? hit = null;
        if (stamp is not null)
        {
            lock (ProbeOpsCache)
            {
                ProbeOpsCache.TryGetValue(game.Name, out hit);
            }

            if (hit is not null && hit.Stamp == stamp && Equals(hit.Game, game) && now - hit.At < ProbeOpsMaxAge.TotalMilliseconds && ProbeFilesUnchanged(hit.Files))
            {
                return hit.Ops;
            }
        }

        List<ReadOp> ops = ScheduleOps(game, true, trimLast: true).Ops;
        NoteProbeOpsBuild(game.Name);
        if (stamp is not null && ProbeFileStamps(ops) is { } files)
        {
            StoreProbeOps(game.Name, new ProbeOpsEntry(game, stamp, now, ops, files, ProbeOpsBytes(ops)), generation, now);
        }
        else
        {
            ForgetProbeOps(game.Name); // 서명을 만들 수 없으면 옛 항목도 쓰지 않음
        }

        return ops;
    }

    private sealed record ProbeOpsEntry(GameSettings Game, string Stamp, long At, List<ReadOp> Ops, (string Path, long Length, long WriteTicks)[] Files, long Bytes);

    private static readonly Dictionary<string, ProbeOpsEntry> ProbeOpsCache = new(StringComparer.OrdinalIgnoreCase); // 자기 자신으로 잠금
    internal static readonly TimeSpan ProbeOpsMaxAge = TimeSpan.FromMinutes(60);
    internal static long ProbeOpsMaxBytes { get; set; } = 64L << 20; // 보관하는 목록 전체의 대략 크기 상한 (시험이 줄일 수 있음)
    internal static Func<long> ProbeOpsClock { get; set; } = () => Environment.TickCount64; // 시험이 시간을 옮길 수 있게 함
    private static readonly Dictionary<string, long> ProbeOpsGenerations = new(StringComparer.OrdinalIgnoreCase); // 게임별 무효화 횟수, ProbeOpsCache 로 잠금
    private static readonly Dictionary<string, int> ProbeOpsBuildCounts = new(StringComparer.OrdinalIgnoreCase); // 게임별 새로 만든 횟수, ProbeOpsCache 로 잠금

    /// 그 게임의 표본용 목록을 새로 만든 횟수 (시험이 재사용을 확인하는 데 씀).
    internal static int ProbeOpsBuildsOf(string game)
    {
        lock (ProbeOpsCache)
        {
            return ProbeOpsBuildCounts.GetValueOrDefault(game);
        }
    }

    private static void NoteProbeOpsBuild(string game)
    {
        lock (ProbeOpsCache)
        {
            ProbeOpsBuildCounts[game] = ProbeOpsBuildCounts.GetValueOrDefault(game) + 1;
        }
    }

    /// 그 게임들의 기억한 표본용 목록의 수와 대략 크기 합 (시험용).
    internal static (int Count, long Bytes) ProbeOpsHeld(params string[] games)
    {
        lock (ProbeOpsCache)
        {
            ProbeOpsEntry[] held = [.. games.Where(ProbeOpsCache.ContainsKey).Select(g => ProbeOpsCache[g])];
            return (held.Length, held.Sum(e => e.Bytes));
        }
    }

    private static long ProbeOpsGeneration(string game)
    {
        lock (ProbeOpsCache)
        {
            return ProbeOpsGenerations.GetValueOrDefault(game);
        }
    }

    private static long ProbeOpsBytes(List<ReadOp> ops) => ops.Sum(o => 64L + 2L * o.Path.Length); // 구조체와 경로 문자열의 상한 쪽 어림

    private static (string Path, long Length, long WriteTicks)[]? ProbeFileStamps(List<ReadOp> ops)
    {
        try
        {
            return [.. ops.Select(o => o.Path).Distinct(StringComparer.OrdinalIgnoreCase).Select(p =>
            {
                var info = new FileInfo(p);
                return info.Exists ? (p, info.Length, info.LastWriteTimeUtc.Ticks) : throw new FileNotFoundException(p);
            })];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null; // 확인할 수 없으면 재사용하지 않음
        }
    }

    private static bool ProbeFilesUnchanged((string Path, long Length, long WriteTicks)[] files)
    {
        try
        {
            foreach ((string path, long length, long ticks) in files)
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length != length || info.LastWriteTimeUtc.Ticks != ticks)
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // 만료된 항목을 치우고, 상한을 넘으면 오래된 것부터 뺍니다. 계산을 시작한 뒤 무효화가 있었으면 저장하지 않음.
    private static void StoreProbeOps(string game, ProbeOpsEntry entry, long generation, long now)
    {
        lock (ProbeOpsCache)
        {
            if (generation != ProbeOpsGenerations.GetValueOrDefault(game) || entry.Bytes > ProbeOpsMaxBytes)
            {
                ProbeOpsCache.Remove(game);
                return;
            }

            ProbeOpsCache[game] = entry;
            foreach (string stale in ProbeOpsCache.Where(p => now - p.Value.At >= ProbeOpsMaxAge.TotalMilliseconds).Select(p => p.Key).ToList())
            {
                ProbeOpsCache.Remove(stale);
            }

            while (ProbeOpsCache.Values.Sum(e => e.Bytes) > ProbeOpsMaxBytes)
            {
                ProbeOpsCache.Remove(ProbeOpsCache.OrderBy(p => p.Value.At).First().Key);
            }
        }
    }

    /// 그 게임의 기억한 표본용 목록을 버리고, 이미 계산 중인 목록이 저장되지 않게 합니다 (새 예열 회, 재배치 시작·끝, 게임 삭제).
    internal static void ForgetProbeOps(string game)
    {
        lock (ProbeOpsCache)
        {
            ProbeOpsCache.Remove(game);
            ProbeOpsGenerations[game] = ProbeOpsGenerations.GetValueOrDefault(game) + 1;
        }
    }

    public static ProbeResult? ProbePartialReadMs(GameSettings game, Func<bool>? canIssue = null) => CacheProbe.Probe(PartialProbeSamples(game, CacheProbe.NextRound(game.Name), reuse: true), canIssue: canIssue);

    /// 끊긴 부분 예열 (game 의 MaxStreamMib 로 잘린 목록) 이 스케줄 순서로 앞에서 bytes 만큼 읽은 구간의 표본을 읽어 잰 결과: 이어 읽기 전에 그 구간이 아직 따뜻한지 봅니다.
    public static ProbeResult? ProbeScheduledHead(GameSettings game, long bytes, Func<bool>? canIssue = null) =>
        CacheProbe.Probe(CacheProbe.PickSamples(Head(ProbeOps(game, reuse: false), bytes), round: CacheProbe.NextRound(game.Name)), canIssue: canIssue);

    /// 선읽기 목록의 앞쪽과 고르게 고른 몇 곳을 읽어 잰 결과 (CacheProbe).
    public static ProbeResult? ProbeReadMs(GameSettings game, Func<bool>? canIssue = null) => CacheProbe.Probe(CacheProbe.PickSamples(PhaseMark?.Invoke(game) is not null ? ScheduleOps(game, true, trimLast: true).Ops : Ops(game), round: CacheProbe.NextRound(game.Name)), canIssue: canIssue); // 점검마다 다른 위치 (앞 점검의 읽기가 캐시를 데우지 않게)
}

internal enum PrewarmPhase { Plan, Calibration, Common, Orbit, Stream }

/// 예열 한 회 동안만 사는 계획 재사용과 단계별 경과 시간. 같은 스레드에서 도는 보정·common·본 스트림이 같은 (게임, 예산) 의 목록을 한 번만 계산하게 하고, 회가 끝나면 사라집니다.
internal sealed class PrewarmRun : IDisposable
{
    [ThreadStatic]
    private static PrewarmRun? _current;

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly long[] _ticks = new long[Enum.GetValues<PrewarmPhase>().Length];
    private (GameSettings Game, long Budget, List<ReadOp> Ops, long GapBytes, bool Fits, string? Stamp)? _plan;
    private int _depth;
    private bool _calibrationCapped;
    private long? _rankedBytes;
    private string? _game;

    /// 이 회의 보정 읽기가 시간 상한에 걸렸음을 알림 (회 밖이면 무시): Summary 가 표시함.
    internal static void NoteCalibrationCapped()
    {
        if (_current is { } run)
        {
            run._calibrationCapped = true;
        }
    }

    // 목록의 입력 (계획·트레이스·예열 전용 옆 파일·가변 표지·캐시 없이 읽는 파일 목록·블록 순위 목록) 의 (존재, 길이, 수정 시각). 메타데이터 조회뿐이며 읽지 못하면 null (재사용 안 함).
    internal static string? InputStamp(GameSettings game) =>
        Stamp(() => [game.Plan, game.Trace, PlanOutput.WarmOnlyPath(game.Trace), AutoTracer.VolatilePath(game), UnbufferedFiles.PathOf(game), LoadRefillPlans.RankedPathOf(game)]) is { } files && PrefetchStreamer.PhaseMark?.Invoke(game) is var phase ? $"{files}|{phase}" : null;

    internal static string? Stamp(Func<string[]> paths)
    {
        try
        {
            return string.Join('|', paths().Select(path =>
            {
                var info = new FileInfo(path);
                return info.Exists ? $"{info.Length}:{info.LastWriteTimeUtc.Ticks}" : "-";
            }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// 이 스레드가 이 게임의 예열 한 회 안인가 (그 게임의 순위 목록을 새로 읽어 이 회의 선택으로 삼는 때, LoadRefillPlans.RankedRows).
    /// 같은 스레드에서 도는 회 안에서만 맞습니다 (회 안에 await·Task.Run 이 들어오면 계산이 회 밖으로 판정되어 기억한 선택을 그대로 씀).
    internal static bool ActiveFor(string game) => _current is { _game: { } name } && string.Equals(name, game, StringComparison.OrdinalIgnoreCase);

    /// 이 회의 예열 선택이 블록 순위 목록에서 담은 바이트를 알림 (회 밖이면 무시): Summary 가 표시함.
    internal static void NoteRankedBytes(long bytes)
    {
        if (_current is { } run)
        {
            run._rankedBytes = bytes;
        }
    }

    /// game: 이 회가 예열하는 게임 (순위 목록을 이 게임에 대해서만 새로 읽게 함). 중첩된 회는 바깥 회의 게임을 그대로 씁니다.
    public static PrewarmRun Begin(string? game = null)
    {
        if (_current is null && game is not null)
        {
            PrefetchStreamer.ForgetProbeOps(game); // 예열이 읽는 동안 파일 배치가 바뀔 수 있어 다음 표본은 목록을 새로 만듦
        }

        PrewarmRun run = _current ??= new PrewarmRun();
        run._game ??= game;
        run._depth++;
        return run;
    }

    public void Dispose()
    {
        if (--_depth == 0)
        {
            _current = null;
        }
    }

    public static PhaseTimer Time(PrewarmPhase phase) =>
        _current is { } run ? new PhaseTimer(run, phase, Stopwatch.GetTimestamp(), run._ticks[(int)PrewarmPhase.Plan]) : default;

    /// 이 회에 계산한 목록이 같은 (게임, 예산) 이면 복사본을 돌려주고, 아니면 build 로 계산합니다 (회 밖에서는 항상 build). 취소 검사는 그대로 합니다.
    public static (List<ReadOp> Ops, long GapBytes, bool FitsBudget) Plan(GameSettings game, long budget, CancellationToken cancellationToken, Func<(List<ReadOp> Ops, long GapBytes, bool FitsBudget)> build)
    {
        if (_current is not { } run)
        {
            return build();
        }

        cancellationToken.ThrowIfCancellationRequested();
        string? stamp = InputStamp(game); // 입력 파일이 회 도중 바뀌었으면 (업데이트 정리 등) 재사용하지 않음. 계산 전에 떠서 계산 중 바뀐 것도 걸림
        if (run._plan is { } p && ReferenceEquals(p.Game, game) && p.Budget == budget && stamp is not null && p.Stamp == stamp)
        {
            return ([.. p.Ops], p.GapBytes, p.Fits);
        }

        long start = Stopwatch.GetTimestamp();
        try
        {
            (List<ReadOp> ops, long gap, bool fits) = build();
            run._plan = (game, budget, [.. ops], gap, fits, stamp);
            return (ops, gap, fits);
        }
        finally
        {
            run._ticks[(int)PrewarmPhase.Plan] += Stopwatch.GetTimestamp() - start;
        }
    }

    /// 각 단계 경과 초와 총 경과 (Begin 부터). Other 는 나머지라 합이 항상 Total 과 같습니다.
    public (double Plan, double Calibration, double Common, double Orbit, double Stream, double Other, double Total) Elapsed()
    {
        double Sec(PrewarmPhase p) => Stopwatch.GetElapsedTime(0, _ticks[(int)p]).TotalSeconds;
        double total = Stopwatch.GetElapsedTime(_started).TotalSeconds;
        double known = _ticks.Sum(t => Stopwatch.GetElapsedTime(0, t).TotalSeconds);
        return (Sec(PrewarmPhase.Plan), Sec(PrewarmPhase.Calibration), Sec(PrewarmPhase.Common), Sec(PrewarmPhase.Orbit), Sec(PrewarmPhase.Stream), total - known, total);
    }

    public string Summary()
    {
        var e = Elapsed();
        return $"plan {e.Plan:F2} s, calibration {e.Calibration:F2} s{(_calibrationCapped ? " (capped)" : string.Empty)}, common {e.Common:F2} s, orbit {e.Orbit:F2} s, stream {e.Stream:F2} s, other {e.Other:F2} s = {e.Total:F2} s{(_rankedBytes is { } ranked ? $", {ranked >> 20} MiB selected from the ranked block list" : string.Empty)}";
    }

    /// 단계 시간 (그 안에서 쓴 계획 계산 시간은 Plan 단계로만 셉니다).
    internal readonly struct PhaseTimer(PrewarmRun? run, PrewarmPhase phase, long start, long planStart) : IDisposable
    {
        public void Dispose()
        {
            if (run is not null)
            {
                run._ticks[(int)phase] += Math.Max(0, Stopwatch.GetTimestamp() - start - (run._ticks[(int)PrewarmPhase.Plan] - planStart));
            }
        }
    }
}

/// 게임 시작 스트림을 건너뛸 조건의 입력 (기본은 모두 건너뛰지 않음, 시험용). Create 는 진짜 판정.
public sealed record DispatchEnv
{
    /// 새 프로세스가 이 시간보다 늦게 시작했으면 같은 시작 무리로 보고 (게임 exe 와 보조 exe 가 동시에 뜸) 이미 돌던 것으로 세지 않습니다.
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    /// 이 프로세스가 시작되기 전에 이미 돌던 이 게임의 다른 프로세스가 있는가.
    public Func<GameSettings, ProcessStart, bool> OtherRunning { get; init; } = (_, _) => false;

    /// 지금 떠 있는 이 게임의 등록 이름 프로세스 (시작한 pid 와 서비스 자신은 뺌). 나이는 GameDispatcher 가 관측한 시작 시각으로 따집니다.
    public Func<GameSettings, ProcessStart, IReadOnlyList<(int Pid, string Exe)>> OtherProcesses { get; init; } = (_, _) => [];

    /// 그 게임의 물리 디스크가 바쁜가 (읽지 못하면 바쁘지 않은 것으로 봄: 지표 없이 첫 시작 스트림까지 막지 않게).
    public Func<GameSettings, bool> DiskBusy { get; init; } = _ => false;

    /// 이 프로세스가 감지된 지 얼마나 됐는가 (Settle 안이면 막 시작한 게임: 그 게임 자신의 읽기를 디스크 바쁨으로 세지 않음).
    public Func<ProcessStart, TimeSpan> Age { get; init; } = s => System.Diagnostics.Stopwatch.GetElapsedTime(s.Timestamp);

    /// 그 게임의 핫 집합이 이미 파일 캐시에 있는가 (Prewarmer.AlreadyWarm). null 은 표본을 얻지 못함 (최근 실제 표본으로 보완).
    public Func<GameSettings, bool?> IsWarm { get; init; } = _ => null;

    /// 현재 표본을 얻지 못했을 때 쓸, 같은 계획·trace 세대의 최근 warm 표본 시각.
    public Func<GameSettings, DateTimeOffset?> RecentWarmProbeAt { get; init; } = _ => null;

    /// 최근 표본의 시작 스트림 보완 유효 기간 (분). 0 이면 보완하지 않습니다.
    public Func<int> RecentWarmProbeMinutes { get; init; } = () => AutoSettings.Default.RewarmMinutes;

    /// 같은 게임의 시작 스트림 사이 최소 간격 (분), 0 = 끔.
    public Func<int> RestreamCooldownMin { get; init; } = () => 0;

    public Func<IReadOnlyCollection<string>, IReadOnlyList<(int Pid, long ReadBytes)>> ReadCounters { get; init; } = ProcessSnapshot.ReadCounters;

    public Func<int> StartStreamCapSeconds { get; init; } = () => AutoSettings.Default.StartStreamCapSeconds;

    /// auto.start_stream_enabled: 거짓이면 게임 시작 스트림을 하지 않습니다 (다른 예열은 그대로).
    public Func<bool> StartStreamEnabled { get; init; } = () => AutoSettings.Default.StartStreamEnabled;

    /// auto.stage_stream_enabled: 거짓이면 이후 실행 파일의 단계 스트림과 첫 스트림의 단계 구분을 하지 않음 (지금 동작 그대로).
    public Func<bool> StageStreamEnabled { get; init; } = () => AutoSettings.Default.StageStreamEnabled;

    /// auto.load_phase_prewarm_enabled: 참이면 구간별 집합이 있는 게임의 실행 파일이 뜰 때 시작·단계 스트림 대신 그 구간의 집합을 다시 참조하고 빠진 것만 채움 (기본 거짓).
    public Func<bool> LoadPhasePrewarmEnabled { get; init; } = () => false;

    /// 구간별 집합 (순서대로 이은 읽기 목록) 의 표본 16곳을 4 KiB 씩 버퍼드로 읽어 (표본 수, 디스크에서 읽힌 느린 표본 수) 를 돌려줌 (상주 여부만 묻는 조회는 없어 표본이 디스크를 읽을 수 있고, 호출한 쪽이 그 읽기를 계상함).
    /// 표본마다 canIssue 를 확인해 거짓이면 멈추고 null (취소·게임 종료·마감). 재지 못하면 null.
    public Func<GameSettings, IReadOnlyList<ReadOp>, Func<bool>, (int Samples, int Slow)?> ResidentProbe { get; init; } = (_, _, _) => null;

    /// 프로세스를 열지 않는 시스템 조회 (ProcessFaults 의 SystemProcessInformation) 로 얻는 등록 이름 프로세스의 (번호, 읽은 누적 바이트, 작업 집합 바이트). 조회할 수 없으면 null: 그 게임에서 구간별 집합 경로를 쓰지 않습니다.
    public Func<IReadOnlyCollection<string>, IReadOnlyList<(int Pid, long ReadBytes, long WorkingSetBytes)>?> PhaseUsage { get; init; } = _ => null;

    /// 추적이 금지된 게임인가 (등록값 또는 폴더 탐지): 집합을 만드는 쪽과 쓰는 쪽이 같은 게이트를 씁니다. 기본은 아님.
    public Func<GameSettings, bool> TraceBlocked { get; init; } = _ => false;

    /// 등록값이나 탐지값에 Easy Anti-Cheat·BattlEye 의 증거가 있는 게임인가 (더 엄한 증거가 함께 있어도 참): 자동 추적이 만든 자료를 입력으로 받아 대상 프로세스의 읽기량을 조회하는 시작·단계 스트림을 시작하지 않습니다. 기본은 아님.
    public Func<GameSettings, bool> AutoTraceOnly { get; init; } = _ => false;

    /// 물리 메모리 (MiB): 구간 읽기의 예산 상한과 게임이 더 가져갈 양의 추정에 씀.
    public Func<double> PhysicalRamMib { get; init; } = () => 16384;

    /// 이름까지 아는 읽기 카운터 (이후 실행 파일의 단계 스트림이 새 프로세스를 가려냄).
    public Func<IReadOnlyCollection<string>, IReadOnlyList<(int Pid, string ExeName, long ReadBytes)>> ReadCountersWithExeNames { get; init; } = ProcessSnapshot.ReadCountersWithExeNames;

    /// 가용 메모리 (MiB): 단계 스트림과 시작 스트림의 메모리 게이트. 기본은 게이트 없음.
    public Func<long> AvailableMib { get; init; } = () => long.MaxValue;

    /// 메모리 목록 (여유 = 빈 + 0 으로 채운 + 대기 우선순위 0~4): 스트림이 묶음마다 여유를 봅니다 (StreamHeadroom). 기본은 여유 무한, null 은 조회 실패.
    public Func<MemoryLists?> Lists { get; init; } = () => new MemoryLists(long.MaxValue, 0);

    /// 읽는 스레드의 I/O 우선순위를 낮춤 (true) 또는 보통으로 되돌림 (false), 바꾸지 못하면 false. 기본은 성공으로 칩니다.
    public Func<bool, bool> SetReadIoLow { get; init; } = _ => true;

    public Func<long> Timestamp { get; init; } = Stopwatch.GetTimestamp;

    /// 증거 대기용 잠. 취소되면 곧바로 돌아옵니다.
    public Action<TimeSpan, CancellationToken> Sleep { get; init; } = (span, ct) => _ = ct.WaitHandle.WaitOne(span);

    /// 이 게임이 아닌 다른 게임의 시작이 디스패처 대기열에 있는가 (게임 이름을 받음): 있으면 증거 대기를 끝냄.
    public Func<string, bool> OtherGameQueued { get; init; } = _ => false;

    /// 짧은 종료 뒤 서비스가 물러나는 실행인가 (게임 이름 기준, QuickExitGuard).
    public Func<string, bool> BackingOff { get; init; } = _ => false;

    public static DispatchEnv Create() => new()
    {
        OtherProcesses = (g, start) => RegisteredOthers(g, ProcessSnapshot.Take(), start.Pid),
        DiskBusy = g => DiskActivity.BusyUnlessBroken(PlanFile.SplitDrive(g.OriginRoot), keepStalled: true), // 표본이 없거나 낡으면 바쁨 (정체가 60 초를 넘어도 게임 보호는 유지), 카운터 고장은 기존대로 바쁘지 않음
        AvailableMib = SystemMemory.AvailableMib,
        Lists = MemoryListInfo.Query,
        SetReadIoLow = low => ThreadIoPriority.TrySet(low ? IoPriority.Low : IoPriority.Normal),
        PhysicalRamMib = () => SystemMemory.TotalBytes() / 1048576d,
        ResidentProbe = SampleResident,
        PhaseUsage = ReadPhaseUsage,
    };

    // 구간별 집합 목록에서 앞쪽 4곳 + 고르게 12곳의 첫 4 KiB 를 버퍼드로 읽어 0.5 ms 를 넘는 (디스크에서 읽힌) 표본 수를 셈
    private static (int Samples, int Slow)? SampleResident(GameSettings game, IReadOnlyList<ReadOp> ops, Func<bool> canIssue)
    {
        List<(string Path, long Offset, int Bytes)> samples = [.. CacheProbe.PickSamples(ops, head: 4, spread: 12, round: CacheProbe.NextRound(game.Name)).Select(s => (s.Path, s.Offset, 4096))];
        ProbeResult? result = CacheProbe.Probe(samples, slowMs: 0.5, canIssue: canIssue);
        return result is { Samples: > 0 } ? (result.Samples, result.Slow) : null;
    }

    // 프로세스를 열지 않고 (NtQuerySystemInformation 한 번) 등록 이름 프로세스의 읽은 누적 바이트와 작업 집합을 얻음. 조회에 실패하면 null.
    private static IReadOnlyList<(int Pid, long ReadBytes, long WorkingSetBytes)>? ReadPhaseUsage(IReadOnlyCollection<string> exeNames)
    {
        var all = new List<ProcessUsage>();
        return ProcessFaults.Snapshot(all)
            ? [.. all.Where(u => u.Pid != Environment.ProcessId && exeNames.Contains(u.Name, StringComparer.OrdinalIgnoreCase)).Select(u => (u.Pid, u.ReadBytes, u.WorkingSetBytes))]
            : null;
    }

    /// 등록 이름 프로세스만 (설치 폴더 아래 미등록 프로세스는 제외, 시작한 pid 와 서비스 자신도 제외).
    internal static IReadOnlyList<(int Pid, string Exe)> RegisteredOthers(GameSettings g, IReadOnlyList<(int Pid, string Exe)> processes, int startPid) =>
        processes.Where(p => p.Pid != startPid && p.Pid != Environment.ProcessId && g.ExeNames.Contains(p.Exe, StringComparer.OrdinalIgnoreCase)).ToList();

    /// 이미지 경로가 게임 폴더 아래인가 (다른 프로세스 판정과 종료 판정이 함께 씁니다).
    internal static bool UnderRoot(GameSettings g, string? imagePath)
    {
        string root = g.OriginRoot.TrimEnd('\\', '/') + "\\";
        return imagePath?.StartsWith(root, StringComparison.OrdinalIgnoreCase) == true;
    }

    internal static bool IsGameRunning(GameSettings g) => IsGameRunning(g, ProcessSnapshot.TakeShared());

    // shortcut: 등록 이름만 봄. 미등록 본체는 자동 등록 게임이면 많이 읽을 때 이름이 학습되고, 수동 등록 게임은 사용자가 실행 파일을 추가해야 실행으로 셈 (설치 폴더 아래 미등록 상주 프로그램이 모든 게임을 막지 않게).
    internal static bool IsGameRunning(GameSettings g, IReadOnlyList<(int Pid, string Exe)> processes) =>
        processes.Any(p => p.Pid != Environment.ProcessId && g.ExeNames.Contains(p.Exe, StringComparer.OrdinalIgnoreCase));

    internal static IReadOnlyList<int> RootPids(GameSettings g, IReadOnlyList<(int Pid, string Exe)> processes, Func<int, string?> imagePath)
    {
        List<int> rooted = [];
        foreach ((int pid, _) in processes)
        {
            if (pid != Environment.ProcessId && UnderRoot(g, SafeImagePath(pid, imagePath)))
            {
                rooted.Add(pid);
            }
        }

        return rooted;
    }

    /// 게임 실행 중 판정의 근거가 된 프로세스를 "이름(pid) 경로" 로 최대 3개 돌려줍니다 (없으면 null, 로그용).
    // 건너뛴 사유 로그용이라 공유 스냅샷을 씀: 같은 디스크의 등록 게임 전체를 게임마다 설명하므로 호출마다 새로 찍으면 한 틱에 수백 번 (한 번 약 10 ms) 찍음.
    internal static string? DescribeBlockers(GameSettings g) => DescribeBlockers(g, ProcessSnapshot.TakeShared(), ProcessSnapshot.ImagePath);

    internal static string? DescribeBlockers(GameSettings g, IReadOnlyList<(int Pid, string Exe)> processes, Func<int, string?> imagePath)
    {
        List<string> found = [];
        foreach ((int pid, string exe) in processes)
        {
            if (pid == Environment.ProcessId)
            {
                continue;
            }

            if (!g.ExeNames.Contains(exe, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            string? path = SafeImagePath(pid, imagePath);
            found.Add(string.IsNullOrEmpty(path) ? $"{exe}({pid})" : $"{exe}({pid}) {path}");
            if (found.Count == 3)
            {
                break;
            }
        }

        return found.Count == 0 ? null : string.Join("; ", found);
    }

    private static string? SafeImagePath(int pid, Func<int, string?> imagePath)
    {
        try
        {
            return imagePath(pid);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or UnauthorizedAccessException or Win32Exception)
        {
            return null;
        }
    }

}

/// 감지된 프로세스를 게임에 대응시켜 스트림을 부릅니다. 같은 게임은 Cooldown 안에 한 번만 (런처·보조 프로세스가 연달아 떠도 중복 읽기 없음).
/// 게임 exe 가 다시 떴을 때 (게임이 이미 도는 중, 직전 스트림이 restream 간격 안, 그 디스크가 바쁨) 는 같은 데이터를 디스크에서 또 읽지 않도록 건너뜁니다. 런처 시작은 예외.
public sealed partial class GameDispatcher
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(60);

    private volatile IReadOnlyList<GameSettings> _games;
    private readonly IGameStreamer _streamer;
    private readonly ILog _log;
    private readonly Func<DateTimeOffset> _now;
    private readonly DispatchEnv _env;
    private readonly DiskReadCoordinator? _coordinator;
    private readonly Action<ProcessStart, PlayStreamResult>? _streamResult;
    private readonly Dictionary<string, DateTimeOffset> _last = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, ProcessStart> _seen = []; // pid -> 서비스가 처음 관측한 시작 (Process.StartTime 을 읽지 않고 나이를 셈)

    public GameDispatcher(IReadOnlyList<GameSettings> games, IGameStreamer streamer, ILog log, Func<DateTimeOffset>? now = null, DispatchEnv? env = null,
        DiskReadCoordinator? coordinator = null, Action<ProcessStart, PlayStreamResult>? streamResult = null)
    {
        _env = env ?? new DispatchEnv();
        _games = games;
        _streamer = streamer;
        _log = log;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _coordinator = coordinator;
        _streamResult = streamResult;
    }

    /// 설정을 다시 읽었을 때 게임 목록만 바꿉니다 (쿨다운은 유지).
    public void SetGames(IReadOnlyList<GameSettings> games)
    {
        IReadOnlyList<GameSettings> before = _games;
        _games = games;
        PrefetchStreamer.ForgetRemovedGames(before.Where(old => !games.Any(game => string.Equals(game.Name, old.Name, StringComparison.OrdinalIgnoreCase))));
    }

    // 건너뛸 이유 (로그 문구), 없으면 null. 싼 판정부터.
    private string? RestreamSkip(GameSettings g, ProcessStart start, DateTimeOffset now)
    {
        int min = _env.RestreamCooldownMin();
        if (min > 0 && _last.TryGetValue(g.Name, out DateTimeOffset prev) && now - prev < TimeSpan.FromMinutes(min))
        {
            return $"last stream {(int)(now - prev).TotalMinutes} min ago, within restream cooldown of {min} min";
        }

        if (_env.OtherRunning(g, start))
        {
            return "game already running";
        }

        if (RunningOther(g, start) is { } who)
        {
            return $"game already running: {who}";
        }

        if (_env.Age(start) < DispatchEnv.Settle)
        {
            bool? warm = _env.IsWarm(g);
            if (warm is true)
            {
                return "already warm";
            }

            int recentWarmMinutes = _env.RecentWarmProbeMinutes();
            if (warm is null && recentWarmMinutes > 0 && _env.RecentWarmProbeAt(g) is { } sampledAt)
            {
                TimeSpan age = now - sampledAt;
                if (age >= TimeSpan.Zero && age <= TimeSpan.FromMinutes(recentWarmMinutes))
                {
                    return $"recent probe warm {(long)age.TotalSeconds}s ago";
                }
            }

            return null; // 막 시작한 게임: 바쁨 검사 대신 캐시 점검, 실제 cold 또는 근거 없는 unknown 은 스트림
        }

        return _env.DiskBusy(g) ? "drive busy" : null;
    }

    // Settle 보다 오래전에 관측된 (또는 관측 기록이 없는 = 서비스 시작 전부터 돌던) 등록 이름 프로세스를 "이름(pid)" 로, 없으면 null. 끝난 pid 의 기록은 여기서 정리.
    private string? RunningOther(GameSettings g, ProcessStart start)
    {
        IReadOnlyList<(int Pid, string Exe)> others = _env.OtherProcesses(g, start);
        foreach (int gone in _seen.Where(kv => kv.Key != start.Pid && g.ExeNames.Contains(kv.Value.ExeName, StringComparer.OrdinalIgnoreCase) && !others.Any(o => o.Pid == kv.Key)).Select(kv => kv.Key).ToList())
        {
            _ = _seen.Remove(gone);
        }

        foreach ((int pid, string exe) in others)
        {
            if (!_seen.TryGetValue(pid, out ProcessStart? seen) || !seen.ExeName.Equals(exe, StringComparison.OrdinalIgnoreCase) || _env.Age(seen) > DispatchEnv.Settle)
            {
                return $"{exe}({pid})";
            }
        }

        return null;
    }

    /// 스트림을 불렀으면 true. 스트림 실패는 로그만 남기고 서비스를 멈추지 않습니다.
    public bool Handle(ProcessStart start, CancellationToken stop = default)
    {
        GameSettings? g = _games.FirstOrDefault(x => x.ExeNames.Contains(start.ExeName, StringComparer.OrdinalIgnoreCase));
        if (g is null)
        {
            return false;
        }

        if (!_seen.TryGetValue(start.Pid, out ProcessStart? first) || !first.ExeName.Equals(start.ExeName, StringComparison.OrdinalIgnoreCase))
        {
            _seen[start.Pid] = start; // 같은 pid 를 다시 감지해도 처음 관측 시각을 지킴 (pid 가 다른 exe 로 재사용되면 새로)
        }

        string queueWait = start.QueueTimestamp > 0
            ? Math.Max(0, Stopwatch.GetElapsedTime(start.QueueTimestamp).TotalMilliseconds).ToString("F1", CultureInfo.InvariantCulture)
            : "unknown";
        _log.Info($"{g.Name}: {start.ExeName} started (pid {start.Pid})" + (start.Route is { } route ? $" via {route}" : string.Empty)
            + $" [detected_at={start.DetectedAt:O}, queue_wait_ms={queueWait}]"); // 경로 표시 (cs_service.ps1 이 "via X" 를 파싱) 뒤에 감지 시각·큐 대기를 분리 기록
        if (!GamePolicy.AllowsPrewarm(g))
        {
            string policy = g.Paused ? "paused" : GamePolicy.ModeName(g.Mode);
            _log.Info($"{g.Name}: start stream skipped (game policy: {policy})");
            ReportStream(start, "skipped", "game policy", null, null, null);
            return false;
        }

        if (_env.AutoTraceOnly(g))
        {
            _log.Info($"{g.Name}: start stream skipped (anti-cheat: only the automatic disk trace is allowed, no stream that queries the game's processes)");
            ReportStream(start, "skipped", "anti-cheat", null, null, null);
            return false;
        }

        if (!_env.StartStreamEnabled())
        {
            _log.Info($"{g.Name}: start stream skipped (auto.start_stream_enabled is false)");
            ReportStream(start, "skipped", "start stream disabled", null, null, null);
            return false;
        }

        if (_env.BackingOff(g.Name))
        {
            _log.Info($"{g.Name}: start stream skipped (quick exit guard: backing off)");
            ReportStream(start, "skipped", "quick exit guard", null, null, null);
            return false;
        }

        if (HandlePhase(g, start, stop) is { } phaseHandled)
        {
            return phaseHandled; // 켜진 대상 게임의 구간: 시작 스트림·단계 스트림 대신 구간별 집합 경로가 맡음
        }

        DateTimeOffset now = _now();
        if (IsLaterStart(g, start))
        {
            return HandleLater(g, start, now, stop);
        }

        if (_last.TryGetValue(g.Name, out DateTimeOffset prev) && now - prev < Cooldown)
        {
            ReportStream(start, "skipped", "start stream cooldown", null, null, null);
            return false;
        }

        if (!LauncherExes.Is(start.ExeName) && RestreamSkip(g, start, now) is { } why)
        {
            _log.Info($"{g.Name}: start stream skipped ({why})");
            ReportStream(start, "skipped", why, null, null, null);
            return false;
        }

        using DiskReadCoordinator.Lease? lease = _coordinator?.TryBegin(g.OriginRoot, "start stream", stop, g.OriginRoot, allowWhileYielded: true, preserveGameKey: g.Name);
        if (_coordinator is not null && lease is null)
        {
            _log.Info($"{g.Name}: start stream skipped (disk yielded)");
            ReportStream(start, "skipped", "disk yielded", null, null, null);
            return false;
        }

        _last[g.Name] = now;
        try
        {
            return StreamFirst(g, start, lease, stop);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested)
        {
            _log.Info($"{g.Name}: start stream cancelled (planning)"); // 계획 도중 대여가 취소됨: 서비스 종료가 아니면 다음 시작 스트림을 막지 않음
            ReportStream(start, "cancelled", "planning cancelled", null, null, null);
            return false;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            ReportStream(start, "cancelled", "service stopping", null, null, null);
            throw;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            _log.Info($"{g.Name}: no trace file yet, nothing to stream"); // 아직 추적을 만들지 않은 게임은 오류가 아님
            ReportStream(start, "skipped", "no trace file", null, null, null);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlanRejectedException or PyValueException or Win32Exception)
        {
            _log.Error($"{g.Name}: stream failed", e);
            ReportStream(start, "failed", e.GetType().Name, null, null, null);
            return false;
        }
        catch (Exception e)
        {
            ReportStream(start, "failed", e.GetType().Name, null, null, null);
            throw;
        }
    }

    private void ReportStream(ProcessStart start, string status, string? reason, long? bytes, double? seconds, double? mbps)
    {
        try
        {
            _streamResult?.Invoke(start, new PlayStreamResult(status, reason, bytes, seconds, mbps));
        }
        catch (Exception e) when (e is not (StackOverflowException or OutOfMemoryException))
        {
            // 기록 실패가 게임 시작 스트림에 영향을 주지 않게 합니다.
        }
    }
}
