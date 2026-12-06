using System.Reflection;
using System.Text.Json.Nodes;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Prefetch;
using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 게임 실행 중 유지 (빠진 범위를 기억하는 다시 만지기): 가짜 환경으로
/// 대상·순서·건너뛰기·읽기 상한·재사용에 맞춘 시점·직렬화를 확인합니다.
public sealed class KeepHoldTests
{
    private const long Mib = 1L << 20;
    private readonly ListLog _log = new();
    private readonly List<IReadOnlyList<ReadOp>> _touched = [];
    private readonly HashSet<string> _running = [];
    private readonly HashSet<string> _sparse = [];
    private DateTimeOffset _now = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    private bool _ladder = true;
    private long _avail = 20000;
    private long _reuse; // 대기 목록 재사용 누계 (조회마다 _reuseStep 만큼 늘어남, 음수면 조회 불가)
    private long _reuseStep = 1100;
    private Action<TimeSpan, CancellationToken>? _sleep;
    private readonly HashSet<string> _findMissing = []; // 찾기 패스가 빠진 것으로 확인하는 파일 (그 파일의 범위마다 경계 하나)
    private int _probeCalls; // 표본 읽기를 부른 횟수
    private long _findDiskPerMiss = 512 * 1024; // 빠진 범위 하나를 알아채는 데 읽는 양
    private readonly List<IReadOnlyList<ReadOp>> _findCalls = []; // 찾기 패스가 받은 목록
    private Action<long, double, Action<long, double>>? _findGroups; // 찾기 패스 도중 읽은 양이 쌓이는 때 (읽은 양, 시간, 알림) 를 흉내
    private long _p5 = -1; // 우선순위 5 대기 양 (MiB, 음수면 모름)
    private Func<IReadOnlyList<ReadOp>, TouchResult?>? _touchOverride; // 순서 패스 배치의 만지기 결과를 바꿈 (디스크 읽기를 흉내)
    private Func<string?>? _findBoundaryOf; // 찾기 패스가 부를 때마다 이 파일에서 이어진 두 지점의 빠짐 (경계) 을 확인하고 멈춤 (null 이면 없음)
    private readonly List<long> _findCaps = []; // 찾기 패스가 받은 디스크 읽기 상한

    private static string F(int n) => @"D:\a\" + n + ".bin";

    private static ReadOp Op(int file, long offsetMib, long lengthMib) => new(F(file), offsetMib * Mib, lengthMib * Mib);

    private static GameSettings Game(string name) => Games.Make(name, name + ".exe");

    private static GameSettings Cheat(string name) => Game(name) with { AntiCheat = "vanguard" }; // 고정을 막는 게임 (안티치트 종류만 다름)

    private static object TouchSerial(Prewarmer p) => typeof(Prewarmer).GetField("_touchSerial", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(p)!;

    private sealed class Streamer(IReadOnlyList<ReadOp> all) : IGameStreamer
    {
        public StreamStats Stream(GameSettings game) => new(30 * Mib, 1, 0, 0.01);

        public IReadOnlyList<ReadOp>? PlannedPrewarmReads(GameSettings game) => all;
    }

    // 8 MiB 범위 여섯 개 (파일 1~5, 파일 2 는 두 번)
    private static readonly ReadOp[] Reads = [Op(1, 0, 8), Op(2, 0, 8), Op(2, 8, 8), Op(3, 0, 8), Op(4, 0, 8), Op(5, 0, 8)];

    private Prewarmer Make(IReadOnlyList<ReadOp> reads, GameSettings? game = null)
    {
        GameSettings a = game ?? Game("a");
        var streamer = new Streamer(reads);
        var p = new Prewarmer([a, Game("b")], streamer, new PrewarmEnv
        {
            AvailableRamMib = () => _avail,
            GameRunning = g => _running.Contains(g.Name),
            ZoneBytes = g => Math.Min(30, g.StreamCapBytes(30 * Mib) / Mib) * Mib,
            TraceExists = _ => true,
            PhysicalRamBytes = () => 64L << 30,
            ProbeReadMs = _ => new ProbeResult(8, 0, 0.2),
            DiskBytesPerSecond = _ => 0,
            CommonFirstOps = (_, _, _) => ([], 0),
            ColdRead = (ops, _) => (new StreamStats(ops.Sum(o => o.Length), 1, 0, 0.01), true),
            StandbyLadderEnabled = () => _ladder,
            Lists = () => _reuseStep < 0 ? null : new MemoryLists(0, _reuse += _reuseStep * Mib, 8000 * Mib, _p5 < 0 ? -1 : _p5 * Mib),
            FindResident = (ops, cap, ct, onGroup) => FakeFind(ops, cap, onGroup),
            TouchRanges = (ranges, ct) =>
            {
                _touched.Add(ranges);
                Assert.True(!_serialChecked || Monitor.IsEntered(TouchSerial(_prewarmer!)), "touching must run under the serialization lock");
                return _touchOverride?.Invoke(ranges) ?? new TouchResult(ranges.Sum(o => o.Length), 0.1, 0, 0, TouchEnd.Completed);
            },
            ListStamp = _ => "s1",
            IsSparse = path => _sparse.Contains(path),
            KeepProbeSamples = (_, _) =>
            {
                _probeCalls++;
                return null;
            },
            Sleep = (t, ct) => _sleep?.Invoke(t, ct),
        }, _log, null, () => _now);
        Assert.True(p.Run(a, "service start").Ran);
        _now += TimeSpan.FromMinutes(2);
        _touched.Clear();
        _prewarmer = p;
        p.Footprint = _ => (0, 3); // 배운 게임 몫이 있음 (0 MiB 라 목표 식은 그대로): 몫이 없을 때의 목표는 따로 시험
        return p;
    }

    private Prewarmer? _prewarmer;

    // 찾기 패스 가짜: _findMissing 의 파일 범위는 빠진 것 (범위마다 경계 하나, 디스크 읽기 _findDiskPerMiss), 나머지는 메모리에 있음. 디스크 읽기가 cap 에 닿으면 멈추고 나머지는 확인하지 않음.
    private FindResult FakeFind(IReadOnlyList<ReadOp> ops, long cap, Action<long, double> onGroup)
    {
        _findCalls.Add(ops);
        _findCaps.Add(cap);
        string? boundaryFile = _findBoundaryOf?.Invoke();
        _findGroups?.Invoke(0, 0, onGroup);
        List<ReadOp> resident = [];
        List<ReadOp> missing = [];
        long disk = 0;
        int boundaries = 0;
        long left = 0;
        bool capReached = false;
        bool boundaryHit = false;
        for (int i = 0; i < ops.Count; i++)
        {
            if (capReached)
            {
                left += ops[i].Length;
                continue;
            }

            if (boundaryFile is not null && string.Equals(ops[i].Path, boundaryFile, StringComparison.OrdinalIgnoreCase))
            {
                (disk, boundaries) = (disk + (2 * _findDiskPerMiss), boundaries + 2);
                left += ops.Skip(i).Sum(o => o.Length); // 경계: 그 뒤 (덜 중요한 쪽) 는 확인하지 않고 남김
                boundaryHit = true;
                break;
            }

            if (_findMissing.Contains(ops[i].Path))
            {
                missing.Add(ops[i]);
                (disk, boundaries) = (disk + _findDiskPerMiss, boundaries + 1);
                capReached = disk >= cap;
            }
            else
            {
                resident.Add(ops[i]);
            }
        }

        long bytes = resident.Sum(o => o.Length);
        return new FindResult(resident, missing, bytes, disk, 0, boundaries, boundaries + 1, boundaries * 40, 1, 0.2, 0.1, capReached, false, 0, left, boundaryHit);
    }
    private bool _serialChecked; // 켜면 TouchRanges 가 직렬화 잠금 안에서 불리는지 확인 (시작 만지기의 첫 호출은 잠금 안에서 부르지 않는 시험 시작 단계를 제외)

    // 붙든 동안 (또는 다시 만지는 동안) seconds 초가 지난 뒤 등록 실행 파일이 끝남. each 는 지난 시간 (초) 을 받아 부름. 쉬는 시간은 시계 대신 이 값으로 셈.
    private void RunFor(double seconds, Action<double>? each = null)
    {
        _ = _running.Add("a");
        double elapsed = 0;
        _sleep = (t, ct) =>
        {
            elapsed += t.TotalSeconds;
            WaitWhileTheSerializationLockIsBusy(); // 가짜 쉬기는 즉시 끝나므로 붙든 동안 따로 도는 스레드 (유지 회차) 가 잠금을 쥔 사이에 잠금을 기다리지 않는 확인이 이어서 건너뛰어지지 않게 함
            each?.Invoke(elapsed);
            if (elapsed > seconds)
            {
                _ = _running.Remove("a");
            }
        };
    }

    // 직렬화 잠금이 풀릴 때까지 (최대 약 50 ms) 쉽니다: 잠금을 기다리지 않는 경로 (이어 붙들기·2 분 점검·다시 붙들기) 는 잠금이 쥐여 있으면 다음 초로 미루는데, 시험의 가짜 쉬기는 시간이 흐르지 않아 그 다음 초가 바로 와 버립니다.
    private void WaitWhileTheSerializationLockIsBusy()
    {
        if (_prewarmer is null)
        {
            return;
        }

        object gate = TouchSerial(_prewarmer);
        for (int i = 0; i < 50; i++)
        {
            if (Monitor.TryEnter(gate))
            {
                Monitor.Exit(gate);
                return;
            }

            Thread.Sleep(1);
        }
    }

    private static List<(string Path, long OffsetMib)> Flat(IEnumerable<IReadOnlyList<ReadOp>> batches) =>
        [.. batches.SelectMany(b => b).Select(o => (o.Path, o.Offset / Mib))];

    // ---- 붙드는 때·대상·순서 ----

    [Fact]
    public void SparseRangesAheadInTheImportanceOrderDoNotEatTheByteLimitOfTheRememberingTouching()
    {
        ReadOp[] gib = [.. Enumerable.Range(0, 12).Select(i => Op(30 + i, 0, 1024))];
        _sparse.Add(F(30));
        _sparse.Add(F(31));
        _sparse.Add(F(32)); // 중요한 순서 앞쪽의 스파스 범위 3 GiB: 만지지 않으므로 가용 메모리의 절반 (10,000 MiB) 상한을 먹으면 안 됨
        Prewarmer p = Make(gib);
        RunFor(20);

        p.TouchAtGameStart(Game("a"), "a.exe");

        List<ReadOp> looked = [.. _findCalls.SelectMany(r => r)]; // 회차가 확인하려고 넘긴 범위 (자른 뒤의 목록)
        Assert.NotEmpty(looked);
        Assert.DoesNotContain(looked, o => _sparse.Contains(o.Path));
        Assert.True(looked.Max(o => o.Offset + o.Length) > 0 && looked.Select(o => o.Path).Distinct().Count() >= 9, $"{looked.Select(o => o.Path).Distinct().Count()} ordinary files looked at");
    }

    [Fact]
    public void TheReuseThresholdListSizeKeepsTheSparseRangesSoTheRememberingTouchingRunsAsOftenAsBeforeAndTheTouchedTargetsLeaveThemOut()
    {
        _sparse.Add(F(3));
        Prewarmer p = Make(Reads); // 8 MiB 범위 여섯 개 (48 MiB) 가운데 파일 3 (8 MiB) 이 스파스
        Type listType = typeof(Prewarmer).GetNestedType("KeepList", BindingFlags.NonPublic)!;
        object list = Activator.CreateInstance(listType)!;

        bool ok = (bool)typeof(Prewarmer).GetMethod("RefreshKeepList", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(p, [Game("a"), list])!;

        Assert.True(ok);
        Assert.Equal(48 * Mib, (long)listType.GetField("Bytes")!.GetValue(list)!); // 재사용 문턱을 정하는 목록 크기는 스파스 범위도 포함 (이 변경 전과 같음)
        var touchable = (IReadOnlyList<ReadOp>)listType.GetField("Touchable")!.GetValue(list)!;
        Assert.Equal(40 * Mib, touchable.Sum(o => o.Length)); // 만질 대상은 스파스를 뺀 목록
        Assert.DoesNotContain(touchable, o => o.Path == F(3));
    }

    // ---- 붙들지 않는 게임의 다시 만지기: 재사용에 맞춘 시점, 두 패스, 빠진 범위를 기억하고 건너뜀 ----

    private int KeptLines() => _log.Lines.Count(l => l.Contains("cache kept while playing ("));

    [Fact]
    public void ARoundRunsAsSoonAsTheReuseCrossesTheThresholdWithoutWaitingTwoMinutes()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        double firstSeen = -1;
        RunFor(60, e =>
        {
            if (firstSeen < 0 && KeptLines() > 0)
            {
                firstSeen = e;
            }
        });

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.InRange(firstSeen, 1, 15); // 두 번째 확인 (최소 간격 10 초) 에서 돔: 2 분 주기가 아님
    }

    [Fact]
    public void WhileLoadingTheKeepRoundStillRetouchesWhatIsInMemoryButLooksForNothingNewAndReadsLittleAndKeepsTheSetWhenTheCapIsHit()
    {
        _findBoundaryOf = () => F(3); // 첫 회차: 파일 3 에서 경계, 그 앞 (파일 1, 2) 만 집합에 들어감
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        var board = new LoadPhaseBoard(_log);
        p.LoadPhases = board;
        int touchedAtLoadingStart = 0;
        int touchedAtLoadingEnd = 0;
        RunFor(40, e =>
        {
            if (e >= 15)
            {
                _ = board.Add("a", new LoadingSample(e, e == 15 ? 100 * Mib : 0, null, false)); // 초 15 에 읽기 신호로 로딩이 시작됨 (실행 파일 시작 없음): 조용한 상태가 초 20 부터 15 초 이어져 초 35 에 끝남
            }

            if (e == 15)
            {
                _findBoundaryOf = () => F(2); // 로딩 중 회차의 보호 패스가 파일 2 에서 경계를 만나 멈춤: 집합에서 빼지 않아야 함
                touchedAtLoadingStart = _touched.Count;
            }

            if (e == 35)
            {
                _findBoundaryOf = null;
                touchedAtLoadingEnd = _touched.Count;
            }
        });

        p.TouchAtGameStart(cheat, "a.exe");

        // 호출: 초 10 (첫 회차, 집합 밖 찾기), 초 20·30 (로딩: 보호 패스만, 2 MiB 상한), 초 40 (보호 패스 + 집합 밖 찾기)
        Assert.Equal([Prewarmer.KeepEmptySetRoundDiskCapBytes, Prewarmer.KeepLoadingProtectDiskCapBytes, Prewarmer.KeepLoadingProtectDiskCapBytes, Prewarmer.KeepProtectDiskCapBytes, Prewarmer.KeepRoundDiskCapBytes], _findCaps);
        Assert.True(touchedAtLoadingEnd > touchedAtLoadingStart, "the in-memory range is retouched while loading"); // 순서 패스는 로딩 중에도 돎
        Assert.Equal(24 * Mib, _findCalls[3].Sum(o => o.Length)); // 로딩 중 파일 2 에서 경계를 만나 멈췄어도 집합은 그대로 (파일 1, 2 의 24 MiB, 잘렸다면 8 MiB)
        Assert.Equal(3 * Mib, board.ServiceReads.Total(cheat.OriginRoot)); // 경계마다 알아챈 읽기 1 MiB 씩 (초 10·20·30) 이 서비스 자신의 읽기로 셈
        Assert.Equal(3 * Mib, board.ServiceReads.CountsOf(cheat.Name).Disk(ServiceReadPath.Keep)); // 경로는 유지 회차
        Assert.Contains(_log.Lines, l => l.Contains("a: loading phase ended after 20 s (quiet for 15 s); held back: keep round disk reads"));
        Assert.Contains(_log.Lines, l => l.Contains("disk reads limited (loading phase)"));
    }

    [Fact]
    public void ASignalLoadingFromTheStartStillLetsTheFirstRoundFindTheSetWithTheSmallCapAndTheOrderPassOnlyStopsAtABatchThatReadsFromDisk()
    {
        ReadOp[] gib = [.. Enumerable.Range(0, 3).Select(i => Op(30 + i, 0, 1024))]; // 16 MiB 배치로 192 개
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(gib, cheat);
        var board = new LoadPhaseBoard(_log);
        p.LoadPhases = board;
        int at15 = 0;
        int at25 = 0;
        int at35 = 0;
        RunFor(40, e =>
        {
            _ = board.Add("a", new LoadingSample(e, 100 * Mib, null, false)); // 초 5 부터 읽기가 계속 많은 경기 안 로딩 (집합이 아직 비어 있음)
            if (e == 15)
            {
                at15 = _touched.Count;
                _touchOverride = ranges => new TouchResult(ranges.Sum(o => o.Length), 0.1, 0, 0, TouchEnd.Completed) { DiskBytes = 64L << 10 }; // 배치마다 조회 잡음 (64 KiB) 만큼 읽힌 것으로 보임: 경계가 아님
            }

            if (e == 25)
            {
                at25 = _touched.Count;
                _touchOverride = ranges => new TouchResult(Mib, 0.1, 0, 0, TouchEnd.NeedsDiskReads) { DiskBytes = Mib }; // 밀려난 범위를 만남: 경계
            }

            if (e == 35)
            {
                at35 = _touched.Count;
            }
        });

        p.TouchAtGameStart(cheat, "a.exe");

        // 초 10: 집합이 비어 있어도 첫 회차가 2 MiB 상한의 찾기로 집합을 만듦 (시작 로딩이 끝나기를 기다리지 않음), 초 20·30·40: 보호 패스만
        Assert.Equal([.. Enumerable.Repeat(Prewarmer.KeepLoadingProtectDiskCapBytes, 4)], _findCaps);
        Assert.Equal(192, at25 - at15); // 잡음은 경계가 아니라 순서 패스가 확인한 3 GiB 전체를 만짐
        Assert.Equal(1, at35 - at25); // 경계 배치에서 끝남
    }

    [Fact]
    public void ARoundDuringALoadingThatStartedWithAnExecutableStartRunsExactlyAsOutsideLoading()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        var board = new LoadPhaseBoard(_log);
        p.LoadPhases = board;
        RunFor(40, e => _ = board.Add("a", new LoadingSample(e, e == 5 ? 100 * Mib : 0, null, e == 5))); // 초 5 에 실행 파일이 뜸 (읽기 신호도 참): 조용한 상태가 초 10 부터 이어져 초 25 에 끝남

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(Prewarmer.KeepEmptySetRoundDiskCapBytes, _findCaps[0]); // 초 10 의 첫 회차: 로딩이 아닐 때와 같은 찾기 상한
        Assert.Equal(Prewarmer.KeepProtectDiskCapBytes, _findCaps[1]);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("loading phase)", StringComparison.Ordinal) || l.Contains("held back", StringComparison.Ordinal));
        Assert.Contains(_log.Lines, l => l.Contains("a: loading phase ended after 20 s (quiet for 15 s)", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFirstRoundsThresholdUsesTheRealSizeOfTheKeepListNotZero()
    {
        // 우선순위 5 대기 4 GiB, 목록 3 GiB: 문턱 512 MiB. 목록 크기를 0 으로 계산하면 1 GiB 라 첫 회차가 10 초 뒤가 아니라 20 초 뒤에 돔
        _p5 = 4096;
        _reuseStep = 300;
        ReadOp[] gib = [.. Enumerable.Range(0, 3).Select(i => Op(30 + i, 0, 1024))];
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(gib, cheat);
        double firstSeen = -1;
        RunFor(40, e =>
        {
            if (firstSeen < 0 && KeptLines() > 0)
            {
                firstSeen = e;
            }
        });

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.InRange(firstSeen, 1, 15);
    }

    [Fact]
    public void WithoutStandbyCacheReuseNoRoundRuns()
    {
        _reuseStep = 0;
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(600);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(0, KeptLines());
        Assert.Single(_touched); // 시작 만지기뿐
    }

    [Fact]
    public void RoundsAreAtLeastTenSecondsApartEvenWhenTheReuseIsHuge()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(60);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(6, KeptLines()); // 10, 20, ..., 60 초
    }

    [Fact]
    public void WhenTheStandbyListsCannotBeReadARoundRunsEveryTwoMinutes()
    {
        _reuseStep = -1;
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(250);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(2, KeptLines()); // 120 초와 240 초
        Assert.Contains(_log.Lines, l => l.Contains("called by the fixed period"));
    }

    [Fact]
    public void TheThresholdIsHalfOfWhatIsLeftAheadOfTheListInPriorityFiveUpToOneGiBWithAFloor()
    {
        Assert.Equal(1L << 30, Prewarmer.ReuseThreshold(new MemoryLists(0, 0, 20000 * Mib), 100 * Mib)); // 앞의 여유가 크면 1 GiB
        Assert.Equal(1000 * Mib, Prewarmer.ReuseThreshold(new MemoryLists(0, 0, 3000 * Mib), 1000 * Mib)); // (3000 - 1000) / 2
        Assert.Equal(64 * Mib, Prewarmer.ReuseThreshold(new MemoryLists(0, 0, 500 * Mib), 1000 * Mib)); // 여유가 없으면 하한 64 MiB
        Assert.Equal(500 * Mib, Prewarmer.ReuseThreshold(new MemoryLists(0, 0, 20000 * Mib, 2000 * Mib), 1000 * Mib)); // 우선순위 6·7 의 대기는 앞의 여유로 세지 않음: 5 만 (2000 - 1000) / 2
    }

    [Fact]
    public void EvenWhenTheLeastImportantHalfIsMissingTheMostImportantPartIsFoundAndTouchedLastInTwoPasses()
    {
        // 목록 [1, 2, 2', 3, 4, 5] 의 덜 중요한 쪽 (4, 5) 이 빠져 있음: 찾기는 중요한 순서로 1~3 을 모으고 순서 패스가 그것을 덜 중요한 것부터 만져 가장 중요한 1 이 마지막
        _findMissing.Add(F(4));
        _findMissing.Add(F(5));
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(12);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(Reads.Select(o => o.Path), _findCalls[0].Select(o => o.Path)); // 찾기 패스는 중요한 순서로 걸음
        List<ReadOp> order = [.. _touched.Skip(1).SelectMany(b => b)]; // 시작 만지기 (사다리) 뒤의 순서 패스
        Assert.Equal(new ReadOp(F(1), 0, 8 * Mib), order[^1]); // 가장 중요한 것이 마지막
        Assert.Equal(new ReadOp(F(3), 0, 8 * Mib), order[0]); // 모은 것 가운데 가장 덜 중요한 것부터
        Assert.DoesNotContain(order, o => o.Path == F(4) || o.Path == F(5)); // 빠진 것은 만지지 않음
    }

    [Fact]
    public void AMissingRangeIsRememberedSoLaterRoundsDoNotLookAtItOrTouchItAndCostNoDiskRead()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        _findMissing.Add(F(2));
        RunFor(45);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.True(KeptLines() >= 3);
        Assert.Equal(1, _findCalls.Count(c => c.Any(o => o.Path == F(2)))); // 처음 발견하는 회차뿐: 그 뒤 회차는 찾지도 만지지도 않음
        Assert.Equal(1, _touched.Count(c => c.Any(o => o.Path == F(2)))); // 시작 만지기의 사다리 한 번 외에는 순서 패스도 만지지 않음
        Assert.Contains(_log.Lines, l => l.Contains("a: cache kept while playing (a.exe)") && l.Contains("0 new missing stretches remembered (16 MiB of the 48 MiB list in all)") && l.Contains("0 MiB read from disk"));
    }

    [Fact]
    public void TheRoundCapStopsTheFindButTheOrderPassStillRunsOnWhatWasCollected()
    {
        _findMissing.Add(F(2));
        _findMissing.Add(F(3));
        _findMissing.Add(F(4));
        _findDiskPerMiss = 20 * Mib; // 경계마다 20 MiB: 두 번째에서 집합이 빈 회차의 상한 32 MiB 를 넘음
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(12);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Contains(_log.Lines, l => l.Contains("cache kept while playing (a.exe)") && l.Contains("disk read cap of the round reached") && l.Contains("MiB left unconfirmed"));
        List<ReadOp> order = [.. _touched.Skip(1).SelectMany(b => b)];
        Assert.Contains(order, o => o.Path == F(1)); // 모은 범위는 순서 패스가 만짐
        Assert.DoesNotContain(order, o => o.Path == F(5)); // 확인하지 못한 범위는 이번에 만지지 않음
    }

    [Fact]
    public void AfterThePlayDiskCapNoNewRangeIsLookedForButTheConfirmedOnesAreStillTouchedAndTheKeepingDoesNotEnd()
    {
        _findMissing.Add(F(3));
        _findMissing.Add(F(4));
        _findMissing.Add(F(5));
        _findDiskPerMiss = 33 * Mib; // 첫 회차 (상한 32 MiB) 와 둘째 회차 (상한 8 MiB) 가 경계 하나에서 각각 상한: 두 회차 만에 플레이 상한 64 MiB 를 넘음 (33, 66)
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(100);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(2, _findCalls.Count(c => c.Any(o => o.Path == F(3) || o.Path == F(4) || o.Path == F(5)))); // 집합 밖 다시 확인은 둘째 회차에서 66 MiB: 그 뒤는 하지 않음 (보호 패스 호출은 따로)
        Assert.Contains(_log.Lines, l => l.Contains("no new range looked for"));
        Assert.DoesNotContain(_log.Lines, l => l.Contains("cache keeping ended") && l.Contains("disk reads of this play"));
        string last = _log.Lines.Last(l => l.Contains("cache kept while playing ("));
        Assert.Contains("no new range looked for", last); // 끝까지 회차가 계속 돔
        IReadOnlyList<ReadOp> lastRound = _touched[^1];
        Assert.DoesNotContain(lastRound, o => o.Path == F(3) || o.Path == F(4) || o.Path == F(5)); // 확인된 범위 (1, 2) 만 만짐
    }

    [Fact]
    public void EvenWhenEverythingIsRememberedAsMissingTheKeepingDoesNotEndWhileTheGameRuns()
    {
        foreach (int f in new[] { 1, 2, 3, 4, 5 })
        {
            _findMissing.Add(F(f));
        }

        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(60); // 게임은 계속 실행 중

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.True(KeptLines() >= 3); // 빠진 범위가 목록의 대부분이어도 유지는 게임이 끝날 때까지 이어짐
        Assert.DoesNotContain(_log.Lines, l => l.Contains("most of the list is remembered as missing"));
    }

    [Fact]
    public void AnUnconfirmedStretchAheadOfTheMostImportantFileDoesNotEndTheKeepingEither()
    {
        _findBoundaryOf = () => F(1); // 가장 중요한 파일 앞에서 이어진 빠짐: 목록 전체가 경계 뒤
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(45);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.True(KeptLines() >= 3);
        Assert.DoesNotContain(_log.Lines, l => l.Contains("cache keeping ended after") && l.Contains("most of the list"));
    }

    [Fact]
    public void TheMemoryAndTheDiskReadTotalOfThePlayAreKeptWhenAnotherExeOfTheSameGameStartsWhileItRuns()
    {
        _findMissing.Add(F(2));
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(25, e =>
        {
            if (e == 15)
            {
                _now += Prewarmer.StartTouchMinGap;
                p.TouchAtGameStart(cheat, "b.exe"); // 유지가 도는 동안 다른 실행 파일이 뜸: 새 유지는 시작하지 않음
            }
        });

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(1, _findCalls.Count(c => c.Any(o => o.Path == F(2)))); // 빠진 범위의 기억이 유지됨
        Assert.Single(_log.Lines, l => l.Contains("cache keeping ended after"));
    }

    [Fact]
    public void TheRoundReleasesTheSerializationLockBetweenGroupsLetsAnotherTouchInAndNeverRestsForASpeedLimit()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        object serial = TouchSerial(p);
        bool before = false;
        bool after = false;
        bool waiterGotItBetween = false;
        bool started = false;
        _findGroups = (_, _, onGroup) =>
        {
            if (started)
            {
                return;
            }

            started = true;
            before = Monitor.IsEntered(serial); // 찾기는 잠금 안에서 시작
            using var got = new ManualResetEventSlim();
            var waiter = new Thread(() =>
            {
                lock (serial) // 다른 실행 파일의 시작 만지기를 흉내: 잠금을 기다림
                {
                    got.Set();
                }
            });
            waiter.Start();
            Thread.Sleep(100); // 대기자가 잠금에서 기다리는 중
            onGroup(128 * Mib, 0.1); // 128 MiB 를 읽음: 잠금을 놓고 양보한 뒤 다시 잡음
            waiterGotItBetween = got.IsSet; // 놓은 사이 대기자가 잡았음
            after = Monitor.IsEntered(serial);
            waiter.Join();
        };
        RunFor(12);
        int shortSleeps = 0;
        Action<TimeSpan, CancellationToken> inner = _sleep!;
        _sleep = (t, ct) =>
        {
            if (t < TimeSpan.FromSeconds(1)) // 속도 제한으로 쉬는 것은 없음
            {
                shortSleeps++;
            }

            inner(t, ct);
        };

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.True(before);
        Assert.True(waiterGotItBetween);
        Assert.True(after);
        Assert.Equal(0, shortSleeps);
    }

    [Fact]
    public void ThePlayCapCountsOnlyTheReadsOfTheLookOutsideTheSetNotThoseOfTheProtectAndOrderPasses()
    {
        _findBoundaryOf = () => F(4); // 집합 밖 (4, 5) 이 매 회차 남음
        _touchOverride = ranges => KeptLines() >= 1 ? new TouchResult(ranges.Sum(o => o.Length), 0.1, 0, 0, TouchEnd.Completed, 30 * Mib) : null; // 회차의 순서 패스 배치마다 디스크 읽기 30 MiB 로 보고 (경계 없이)
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(45);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.True(KeptLines() >= 4);
        Assert.True(_findCalls.Count(c => c.Any(o => o.Path == F(4))) >= 4); // 순서 패스가 수백 MiB 를 읽은 것으로 보고해도 집합 밖 다시 확인은 매 회차 계속됨
        Assert.DoesNotContain(_log.Lines, l => l.Contains("no new range looked for"));
    }

    [Fact]
    public void WhenTheTailWasPushedOutTheProtectPassTouchesTheMostImportantFirstCutsTheTailAndTheOrderPassTouchesTheRestLeastImportantFirstToTheEnd()
    {
        _findBoundaryOf = () => KeptLines() >= 1 ? F(4) : null; // 첫 회차 뒤 꼬리 (4, 5) 가 밀려남
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(25);

        p.TouchAtGameStart(cheat, "a.exe");

        IReadOnlyList<ReadOp> protect = _findCalls[1]; // 둘째 회차의 첫 찾기 = 보호 패스: 집합 전체를 가장 중요한 것부터
        Assert.Equal(new ReadOp(F(1), 0, 8 * Mib), protect[0]);
        Assert.Equal(KeepHoldTests.Reads.Select(o => o.Path), protect.Select(o => o.Path));
        Assert.Equal(Prewarmer.KeepProtectDiskCapBytes, _findCaps[1]);
        IReadOnlyList<ReadOp> lastBatch = _touched[^1];
        IReadOnlyList<ReadOp> firstOfRound = _touched[^2];
        Assert.Equal(new ReadOp(F(1), 0, 8 * Mib), lastBatch[^1]); // 순서 패스의 끝: 가장 중요한 것이 두 번째로 (회차 처음의 보호 패스에 이어) 만져짐
        Assert.Equal(new ReadOp(F(3), 0, 8 * Mib), firstOfRound[0]); // 경계에서 꼬리를 뺀 뒤 남은 것 가운데 가장 덜 중요한 것부터
        Assert.DoesNotContain(_touched.TakeLast(2).SelectMany(b => b), o => o.Path == F(4) || o.Path == F(5)); // 경계 뒤는 이번 회차에 만지지 않음
    }

    [Fact]
    public void AnOrderPassThatReadsFromDiskInSeveralBatchesBelowTheCapStillRunsToTheMostImportantEnd()
    {
        _touchOverride = ranges => KeptLines() >= 1 && ranges.Any(o => o.Path == F(5) || o.Path == F(3))
            ? new TouchResult(8 * Mib, 0.1, 0, 0, TouchEnd.NeedsDiskReads, 10 * Mib, 0, 0, 0, 0, StopReason.HardFaults) // 배치마다 10 MiB: 세 번이라 합 30 MiB 로 순서 패스 상한 (32 MiB) 아래
            : null;
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(25);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(new ReadOp(F(1), 0, 8 * Mib), _touched[^1][^1]); // 읽기가 여러 번 나도 상한 아래면 가장 중요한 쪽까지 만짐
    }

    [Fact]
    public void AnOrderPassThatReadsMoreThanTheCapEndsThereAndTheProtectPassHadAlreadyTouchedTheWholeSet()
    {
        _touchOverride = ranges => KeptLines() >= 1
            ? new TouchResult(8 * Mib, 0.1, 0, 0, TouchEnd.NeedsDiskReads, 20 * Mib, 0, 0, 0, 0, StopReason.HardFaults) // 배치마다 20 MiB: 둘째 배치에서 상한 32 MiB 를 넘음
            : null;
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(25);

        p.TouchAtGameStart(cheat, "a.exe");

        IReadOnlyList<ReadOp> protect = _findCalls[1]; // 둘째 회차의 보호 패스: 집합 전체를 가장 중요한 것부터 이미 만짐
        Assert.Equal(Reads.Select(o => o.Path), protect.Select(o => o.Path));
        Assert.Equal(new ReadOp(F(1), 0, 8 * Mib), protect[0]);
        Assert.DoesNotContain(_touched[^1], o => o.Path == F(1)); // 순서 패스는 상한에 닿아 가장 중요한 쪽까지 가지 않고 끝남
        Assert.Contains(_log.Lines, l => l.Contains("order pass stopped at the disk read cap"));
    }

    [Fact]
    public void ARoundWithAnEmptySetOnlyLooksOutsideItWithTheLargerCapAndLaterRoundsUseTheProtectAndTheNormalCaps()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(25);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(Prewarmer.KeepEmptySetRoundDiskCapBytes, _findCaps[0]); // 집합이 빈 첫 회차는 집합 밖 확인만, 회차 상한을 크게
        Assert.Equal(Prewarmer.KeepProtectDiskCapBytes, _findCaps[1]); // 집합이 생긴 뒤에는 보호 패스가 먼저
        Assert.Equal(Reads.Select(o => o.Path), _findCalls[0].Select(o => o.Path));
    }

    [Fact]
    public void LaterRoundsTouchOnlyTheConfirmedSetAndDoNotRunTheFindWhenNothingIsOutsideIt()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(35);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.True(KeptLines() >= 3);
        Assert.Equal(KeptLines(), _findCalls.Count); // 회차마다 찾기는 하나: 첫 회차는 집합 밖 (집합 만들기), 그 뒤는 보호 패스 (집합 밖이 없어 다시 확인은 안 함)
        Assert.All(_findCalls.Skip(1), c => Assert.Equal(Reads.Select(o => o.Path), c.Select(o => o.Path))); // 보호 패스는 집합 전체를 가장 중요한 것부터
        IReadOnlyList<ReadOp> last = _touched[^1];
        Assert.Equal(new ReadOp(F(1), 0, 8 * Mib), last[^1]); // 순서 패스: 가장 중요한 것이 마지막
    }

    [Fact]
    public void ABoundaryCutsOffTheLessImportantRestFromTheSetButItIsLookedAtAgainOutsideTheSetEveryRound()
    {
        _findBoundaryOf = () => F(3); // 파일 3 에서 경계: 1, 2 만 집합에 들고 3~5 는 집합 밖
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        RunFor(25);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Contains(_log.Lines, l => l.Contains("cache kept while playing (a.exe)") && l.Contains("set 24 MiB") && l.Contains("24 MiB cut off by a boundary") && l.Contains("0 MiB left out as holes"));
        Assert.True(_findCalls.Count >= 2);
        Assert.Equal([F(3), F(4), F(5)], _findCalls.Skip(1).First(c => c.Any(o => o.Path == F(3))).Select(o => o.Path)); // 다음 회차의 집합 밖 다시 확인은 집합 밖만 중요한 순서로 (보호 패스는 집합만)
        Assert.DoesNotContain(_touched[^1], o => o.Path == F(3) || o.Path == F(4) || o.Path == F(5)); // 순서 패스는 집합만 만짐
    }

    [Fact]
    public void AnOrderPassBatchThatReadFromDiskRemovesOnlyThatRangeFromTheSetAndTheSameFilesLaterRangesAreStillTouched()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        bool fired = false;
        _touchOverride = ranges =>
        {
            if (!fired && KeptLines() >= 1 && ranges.Any(o => o.Path == F(3))) // 둘째 회차의 순서 패스에서 파일 3 의 배치가 디스크 읽기를 만남
            {
                fired = true;
                return new TouchResult(8 * Mib, 0.1, 0, 0, TouchEnd.NeedsDiskReads, 4 * Mib, 0, 0, 0, 0, StopReason.HardFaults);
            }

            return null;
        };
        RunFor(35);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.True(fired);
        Assert.Contains(_findCalls, c => c.Count == 1 && c[0].Path == F(3)); // 집합에서 빠진 그 범위만 다음 회차에 집합 밖으로 다시 확인 (구멍으로 기억하지 않음)
        Assert.Contains(_touched.Skip(1), b => b.Any(o => o.Path == F(2) && o.Offset == 8 * Mib)); // 같은 파일 뒤 범위도 계속 만짐 (같은 파일을 통째로 건너뛰지 않음)
        Assert.Contains(_log.Lines, l => l.Contains("cache kept while playing (a.exe)") && l.Contains("0 new missing stretches remembered (0 MiB of the 48 MiB list in all)"));
    }

    [Fact]
    public void ARoundTouchesTheLeastImportantFirstSoTheMostImportantIsLastAndRunsUnderTheSerializationLock()
    {
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(Reads, cheat);
        _serialChecked = true;
        RunFor(12);

        p.TouchAtGameStart(cheat, "a.exe");

        List<IReadOnlyList<ReadOp>> round = [.. _touched.Skip(1)]; // 시작 만지기 (사다리 한 번) 다음의 회차
        Assert.Equal(new ReadOp(F(1), 0, 8 * Mib), round[^1][^1]); // 가장 중요한 (목록 맨 앞) 블록이 마지막
        Assert.Equal(new ReadOp(F(5), 0, 8 * Mib), round[0][0]); // 가장 덜 중요한 것부터
    }

    [Fact]
    public void TheOldKeepHoldAndKeepSparseKeysAreReadAndIgnoredButOtherUnknownKeysAreRejected()
    {
        Assert.True(ParseMemory("{}").KeepHoldWrittenFiles); // 기본 켜짐
        Assert.False(ParseMemory("""{"keep_hold_written_files":false}""").KeepHoldWrittenFiles);
        Assert.Throws<SettingsException>(() => ParseMemory("""{"keep_hold_written_files":1}"""));
        Assert.Equal(MemorySettings.Default, ParseMemory("""{"keep_hold":false,"keep_sparse":false}""")); // 이 PC 의 설정 파일에 남아 있는 옛 키: 오류 없이 무시
        Assert.Equal(MemorySettings.Default, ParseMemory("""{"keep_hold":true,"keep_sparse":true}"""));
        Assert.Throws<SettingsException>(() => ParseMemory("""{"keep_holds":false}"""));
    }

    [Fact]
    public void TheIdleLiftOfWrittenFilesIsOffByDefaultAndMustBeABoolean()
    {
        Assert.False(ParseMemory("{}").IdleLiftWrittenFiles);
        Assert.True(ParseMemory("""{"idle_lift_written_files":true}""").IdleLiftWrittenFiles);
        Assert.False(ParseMemory("""{"idle_lift_written_files":false}""").IdleLiftWrittenFiles);
        Assert.Throws<SettingsException>(() => ParseMemory("""{"idle_lift_written_files":1}"""));
        Assert.True(ParseMemory("""{"idle_lift_written_files":true}""").KeepHoldWrittenFiles); // 다른 키는 그대로
    }

    [Fact]
    public void TheHoldFloorDefaultsTo4096IsReadAndFallsBackToTheDefaultOutsideItsRange()
    {
        Assert.Equal(4096, ParseMemory("{}").EffectiveHoldFloorMib);
        Assert.Equal(2048, ParseMemory("""{"hold_floor_mib":2048}""").EffectiveHoldFloorMib);
        Assert.Equal(1024, ParseMemory("""{"hold_floor_mib":1024}""").EffectiveHoldFloorMib);
        Assert.Equal(16384, ParseMemory("""{"hold_floor_mib":16384}""").EffectiveHoldFloorMib);
        MemorySettings low = ParseMemory("""{"hold_floor_mib":1023}""");
        Assert.False(low.HoldFloorInRange); // 범위 밖: 설정 오류가 아니라 기본값으로 대신하고 지시 파일을 만들 때 경고를 남김
        Assert.Equal(4096, low.EffectiveHoldFloorMib);
        Assert.Equal(4096, ParseMemory("""{"hold_floor_mib":99999999999}""").EffectiveHoldFloorMib);
        Assert.Throws<SettingsException>(() => ParseMemory("""{"hold_floor_mib":"4096"}"""));
        Assert.Throws<SettingsException>(() => ParseMemory("""{"hold_floor_mib":4096.5}"""));
    }

    private static MemorySettings ParseMemory(string memory)
    {
        var root = new JsonObject
        {
            ["games"] = new JsonArray(new JsonObject
            {
                ["name"] = "mw4",
                ["exe_names"] = new JsonArray("game.exe"),
                ["trace"] = @"C:\ProgramData\AsterCache\plans\mw4.prefetch.json",
                ["plan"] = @"C:\ProgramData\AsterCache\plans\mw4.plan.json",
                ["origin_root"] = @"D:\Games\MW4",
                ["allowed_roots"] = new JsonArray(@"D:\Games"),
                ["volume_label"] = "GAMES",
            }),
            ["memory"] = JsonNode.Parse(memory),
        };
        return SettingsStore.Parse(root.ToJsonString(), @"C:\ProgramData\AsterCache\plans").Memory;
    }

    [Fact]
    public void TheHoldCheckAndReleaseAreShownInTheServiceActivityOfTheSecond()
    {
        var activity = new ServiceActivity();
        using (activity.Enter(ServiceOp.Hold))
        {
        }

        using (activity.Enter(ServiceOp.Check))
        {
        }

        using (activity.Enter(ServiceOp.Release))
        {
        }

        Assert.Equal("hold+check+release", activity.Collect());
    }

    // ---- 다시 붙들기 (하한 때문에 내놓은 것을 되붙듦) ----

    private static void Feed(LoadPhaseBoard board, double e, bool loading, long? queue)
    {
        _ = board.Add("a", new LoadingSample(e, loading ? 100 * Mib : 0, null, false)); // 읽기가 많으면 신호 로딩, 아니면 조용함
        if (queue is { } q)
        {
            board.NoteQueue("a", q);
        }
    }

    [Fact]
    public void WhileLoadingTheOrderPassStopsAtTheRoundDiskReadCapEvenWhenNoBatchIsABoundary()
    {
        ReadOp[] gib = [.. Enumerable.Range(0, 3).Select(i => Op(30 + i, 0, 1024))];
        GameSettings cheat = Cheat("a");
        Prewarmer p = Make(gib, cheat);
        var board = new LoadPhaseBoard(_log);
        p.LoadPhases = board;
        int at15 = 0;
        int at25 = 0;
        RunFor(40, e =>
        {
            _ = board.Add("a", new LoadingSample(e, 100 * Mib, null, false)); // 초 5 부터 읽기가 계속 많은 경기 안 로딩
            if (e == 15)
            {
                at15 = _touched.Count;
                _touchOverride = ranges => new TouchResult(ranges.Sum(o => o.Length), 0.1, 0, 0, TouchEnd.Completed) { DiskBytes = 8 * Mib }; // 흩어진 빈 블록: 배치마다 8 MiB 가 디스크에서 읽힘 (경계는 아님)
            }

            if (e == 25)
            {
                at25 = _touched.Count;
            }
        });

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(5, at25 - at15); // 초 20 의 회차: 8 MiB 씩 다섯 배치 (40 MiB) 에서 32 MiB 상한을 넘어 끝남, 3 GiB 전체 (192 배치) 를 만지지 않음
    }

    [Fact]
    public void AGameThatCannotBeHeldTakesTheReuseBaselineAfterTheStartTouchAsBefore()
    {
        GameSettings cheat = Cheat("a");
        _reuseStep = 0;
        Prewarmer p = Make(Reads, cheat);
        _touchOverride = ranges =>
        {
            _reuse += 5000 * Mib; // 시작 만지기 동안의 재사용 (기준값에 들어가면 첫 회차가 바로 돎)
            return null;
        };
        RunFor(60);

        p.TouchAtGameStart(cheat, "a.exe");

        Assert.Equal(0, KeptLines()); // 시작 만지기가 끝난 뒤 늘어난 재사용이 없으므로 2 분 주기 전에는 회차가 없음
    }
}
