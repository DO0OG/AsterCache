using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AsterCache.Core.Settings;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 옛 서비스가 기록 전용일 때: 시작·게임 시작·게임 중·종료·주기 점검·설정 다시 읽기 전 과정에서 게임 디스크를 읽는 가짜 호출이 0 이고,
/// 기록·추적 쪽 출력은 일반 경로와 같은지 고정합니다.
[Collection("LoadPhaseStatics")] // Worker 생성자가 구간별 범위 목록 연결의 정적 값을 덮어쓰므로 범위 목록 계획 테스트와 차례로 실행함
public sealed class RecordOnlyLifecycleTests
{
    private sealed record Outcome(
        int StreamCalls, int ReapplyEnvCalls, int PrewarmEnvCalls, int YieldSets, int PlanCalls, int TraceStarts, string PlaySamples, int ColdPlans = 0, int Scans = 0);

    [Fact]
    public async Task RecordOnlyServiceMakesNoGameDiskReadCallThroughTheWholeLifecycle()
    {
        Outcome outcome = await RunLifecycle(recordOnly: true);

        Assert.Equal(0, outcome.StreamCalls); // 시작·단계·보충·트리거 스트림
        Assert.Equal(0, outcome.ReapplyEnvCalls); // 재적용의 계획 읽기·해시·배치 조회·이동
        Assert.Equal(0, outcome.PrewarmEnvCalls); // 예열이 시작되면 가장 먼저 부르는 구역 크기·추적 확인
        Assert.Equal(0, outcome.YieldSets); // 배경 양보
        Assert.Equal(0, outcome.PlanCalls); // 자동 재배치의 계획 만들기
    }

    [Fact]
    public async Task RecordOnlyAndNormalPathsWriteTheSamePlayRecordAndTheSameTraceStarts()
    {
        Outcome normal = await RunLifecycle(recordOnly: false);
        Outcome recordOnly = await RunLifecycle(recordOnly: true);

        Assert.True(normal.StreamCalls + normal.PrewarmEnvCalls + normal.ReapplyEnvCalls > 0, "가짜가 일반 경로의 읽기를 세지 못하면 이 시험은 아무것도 고정하지 못함");
        Assert.Equal(1, normal.TraceStarts);
        Assert.Equal(normal.TraceStarts, recordOnly.TraceStarts);
        Assert.Equal(normal.PlaySamples, recordOnly.PlaySamples);
    }

    [Fact]
    public async Task RecordOnlyServiceNeverEnumeratesProfilesEvenWhenAPrewarmerIsHandedToWorkerAndAutoMode()
    {
        // 대조: 같은 틀 (같은 발견·주기 틱 반복) 의 일반 모드는 프로필을 열거함 (가짜가 열거를 세지 못하면 아래 0 이 아무것도 고정하지 못함)
        Outcome control = await RunLifecycle(recordOnly: false, handPrewarm: true);
        Outcome recordOnly = await RunLifecycle(recordOnly: true, handPrewarm: true);

        Assert.True(control.Scans > 0 && recordOnly.Scans > 0, "발견이 실제로 불리지 않았음"); // 기록 전용도 게임이 꺼져 있으면 발견은 돎
        Assert.True(control.ColdPlans > 0, "일반 모드가 발견·주기 틱을 반복해도 프로필 열거를 세지 못함");
        Assert.Equal(0, recordOnly.ColdPlans); // 발견 주기 (AutoRelocator.RetryEvery) 를 여러 번 넘겨도 열거 0
        Assert.Equal(0, recordOnly.StreamCalls); // 예열 읽기
    }

    private static async Task<Outcome> RunLifecycle(bool recordOnly, bool handPrewarm = false)
    {
        using var dir = new TempDir();
        using var rig = new AutoRig();
        var log = new ListLog();
        var streamer = new FakeStreamer();
        var watcher = new Capturing();
        int reapplyCalls = 0;
        int prewarmCalls = 0;
        int coldPlans = 0;
        GameSettings game = Games.Make("record only", "record-only-game.exe") with { OriginRoot = @"D:\Games\record-only" };
        AsterSettings settings = new AsterSettings(1000, [game]) with { Auto = AutoSettings.Default with { Relocate = true } };

        rig.Editor.Add(rig.Input("record-only", "record-only-game.exe", @"D:\Games\record-only", "auto"));
        rig.Reload();
        if (handPrewarm)
        {
            rig.Settings = rig.Settings with { Auto = rig.Settings.Auto with { Enabled = true, Discover = true, Relocate = true, FullPrewarm = true } }; // 발견·재배치·기록 없는 예열을 모두 켬
            rig.Status.MarkPlayed("record-only", "auto", AutoStage.WaitingIdle, rig.World.Now - TimeSpan.FromDays(1)); // 콜드 예열은 플레이한 게임만 대상
        }

        rig.World.Session = new FakeTrace();
        rig.World.Running = true;
        GameSettings registered = rig.Settings.Games[0];
        settings = settings with { Games = [registered] };

        var prewarm = new Prewarmer([registered], streamer, new PrewarmEnv
        {
            AvailableRamMib = () =>
            {
                _ = Interlocked.Increment(ref prewarmCalls);
                return 99999;
            },
            GameRunning = _ => false,
            ZoneBytes = game =>
            {
                _ = Interlocked.Increment(ref prewarmCalls);
                return 1L << 20;
            },
            TraceExists = game =>
            {
                _ = Interlocked.Increment(ref prewarmCalls);
                return !handPrewarm; // 손에 쥐여 주는 시험은 추적이 없는 (차가운) 게임으로 만들어 프로필 열거를 부르게 함
            },
            ColdPlanner = handPrewarm
                ? (_, _, _, _) =>
                {
                    _ = Interlocked.Increment(ref coldPlans);
                    return AsterCache.Prefetch.ColdPlan.None("no engine profile matched");
                }
            : null,
        }, log);
        prewarm.SetAuto(rig.Settings.Auto);
        var auto = new AutoMode(rig.Editor, rig.World.Env(), rig.Status, rig.Log, rig.Settings, handPrewarm ? prewarm : null, recordOnly: recordOnly);
        var yieldWorld = new YieldWorld();
        _ = yieldWorld.Add(50, "big.exe", wsMib: 500);
        BackgroundYield yielder = yieldWorld.Yielder(() => settings, log);
        var checker = new ReapplyChecker(new ReapplyEnv
        {
            CanApply = true,
            GameRunning = _ => false,
            DiskBusy = _ => false,
            LoadPlan = _ => throw Counted(ref reapplyCalls),
            Extents = _ => throw Counted(ref reapplyCalls),
            Stat = _ => throw Counted(ref reapplyCalls),
            RealPath = Path.GetFullPath,
            Apply = (_, _, _, _) => throw Counted(ref reapplyCalls),
        }, log);
        var coordinator = new DiskReadCoordinator(new VolumeDisks(_ => new HashSet<uint> { 1 }, () => 0), log);
        var recorder = new PlayRecorder(dir.Combine("play_samples.json"), log, _ => null, () => 16000, sampleInterval: TimeSpan.FromMilliseconds(5), timestamp: () => 1000);
        var reloader = new SettingsReloader(() => null, () => settings, _ => (watcher, null), log, null);
        var quiet = new BootQuiet(() => (long)TimeSpan.FromDays(1).TotalMilliseconds, () => false, log);
        Worker worker = recordOnly && !handPrewarm
            ? LegacyServiceMode.CreateWorker(settings, log, watcher, null, streamer, checker, auto, reloader, new DispatchEnv(), coordinator, recorder, yielder, null, null)
            : new Worker(settings, log, watcher, null, streamer, checker, prewarm: prewarm, auto: auto, reload: reloader, dispatchEnv: new DispatchEnv(), coordinator: coordinator,
                playRecorder: recorder, backgroundYield: yielder, quiet: quiet, recordOnly: recordOnly);
        Assert.Equal(recordOnly, worker.IsRecordOnly);

        try
        {
            await worker.StartAsync(CancellationToken.None); // 서비스 시작과 부팅 뒤 단계
            await WaitUntil(() => watcher.OnStart is not null);
            await Task.Delay(300);
            watcher.OnStart!(new ProcessStart(77, registered.ExeNames[0], Stopwatch.GetTimestamp()) { DetectedAt = DateTimeOffset.UtcNow }); // 게임 시작
            await WaitUntil(() => coordinator.IsRegistered(registered.Name)); // 시작 이벤트가 처리되어 디스크 양보에 등록됨
            Tick(worker); // 게임 중 주기 점검
            await Task.Delay(300);
            worker.CompleteDetectedExit(registered, unseen: false); // 게임 종료
            await WaitUntil(() => File.ReadAllText(dir.Combine("play_samples.json")).Contains("endedAt", StringComparison.Ordinal));
            Tick(worker); // 종료 뒤 주기 점검
            worker.Apply(settings with { PollMs = 250 }); // 설정 다시 읽기
            Tick(worker);
            rig.World.Running &= !handPrewarm; // 발견 시험은 가짜 게임을 종료 상태로 둠 (기록 전용은 게임이 도는 동안 발견을 미룸)
            rig.World.Now = handPrewarm ? DateTimeOffset.UtcNow : rig.World.Now; // 종료 추적기는 실제 시계로 종료 시각을 적으므로, 가짜 시계를 그 뒤로 옮겨 놓아야 재예열 대기가 풀림
            for (int i = 0; handPrewarm && i < 3; i++)
            {
                rig.World.Now += AutoRelocator.RetryEvery + TimeSpan.FromMinutes(1); // 발견 주기를 넘김
                auto.DiscoverAndFeed(); // 실제 발견 루프가 주기마다 부르는 한 번
                auto.RelocateTick(new ReapplyGate(), CancellationToken.None);
                Tick(worker);
                await Task.Delay(100);
            }

            await Task.Delay(300);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        return new Outcome(streamer.Calls.Count, Volatile.Read(ref reapplyCalls), Volatile.Read(ref prewarmCalls), yieldWorld.Sets.Count,
            rig.World.PlanZones.Count + rig.World.PlanStarts.Count, rig.World.TraceStarts, Normalize(File.ReadAllText(dir.Combine("play_samples.json"))), Volatile.Read(ref coldPlans), rig.World.ScanCalls);
    }

    private static InvalidOperationException Counted(ref int counter)
    {
        _ = Interlocked.Increment(ref counter);
        return new InvalidOperationException("game disk read");
    }

    private static void Tick(Worker worker)
    {
        var due = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        worker.ReapplyTick(DateTimeOffset.UtcNow - TimeSpan.FromMinutes(2), due, new HashSet<string>(StringComparer.Ordinal), CancellationToken.None);
    }

    /// 일반 경로에만 있는 시작 스트림 결과(startStream)와 실행마다 새로 만드는 번호(sessionId), 시점 경쟁에 따라 달라지는 총계(total)를 빼고 시각을 가린 기록 전체.
    private static string Normalize(string json)
    {
        JsonNode root = JsonNode.Parse(json)!;
        Strip(root);
        return Regex.Replace(root.ToJsonString(), @"\d{4}-\d\d-\d\dT[\d:.]+(?:\u002B|Z)?[\d:]*", "<time>"); // 실행마다 다른 벽시계 값
    }

    private static void Strip(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                _ = obj.Remove("startStream");
                _ = obj.Remove("sessionId");
                _ = obj.Remove("total"); // 종료 유예 중 사라진 시각을 잡았는지 (틱 스레드와의 경쟁) 에 따라 비어 있거나 0초짜리 총계가 되므로 비교에서 뺌
                foreach ((_, JsonNode? child) in obj)
                {
                    Strip(child);
                }

                break;
            case JsonArray array:
                foreach (JsonNode? child in array)
                {
                    Strip(child);
                }

                break;
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 400 && !Safe(condition); i++)
        {
            await Task.Delay(10);
        }

        Assert.True(Safe(condition), "condition was not met before the timeout");
    }

    private static bool Safe(Func<bool> condition)
    {
        try
        {
            return condition();
        }
        catch (IOException)
        {
            return false;
        }
    }

    private sealed class Capturing : IProcessWatcher
    {
        public volatile Action<ProcessStart>? OnStart;

        public async Task RunAsync(Action<ProcessStart> onStart, CancellationToken cancellationToken)
        {
            OnStart = onStart;
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // 종료
            }
        }
    }
}
