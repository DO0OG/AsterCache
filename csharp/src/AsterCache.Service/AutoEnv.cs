using System.Collections.Concurrent;
using AsterCache.Core;
using AsterCache.Core.Apply;
using AsterCache.Core.Discovery;
using AsterCache.Core.Logging;
using AsterCache.Core.Model;
using AsterCache.Core.Plan;
using AsterCache.Core.Settings;
using AsterCache.Core.Tier;
using AsterCache.Core.Trace;
using AsterCache.Core.Volume;
using AsterCache.Tracer;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 자동 추적이 쓰는 ETW 세션 하나. 테스트는 가짜로 바꿉니다.
public interface IAutoTrace : IDisposable
{
    long EventsLost => IoRequests?.EventsLost ?? 0;

    /// 세션을 멈춘 뒤의 디스크 읽기 요청 표 (집계를 켜지 않았으면 null).
    IoRequestSnapshot? IoRequests => null;

    /// 종료 뒤 파일 배치 로그에 쓸 개별 디스크 읽기 완료입니다.
    PerReadDiskReadSnapshot? PerReadDiskReads => null;

    /// 종료 뒤 저장할 파일 수준 이벤트 (열기·읽기 요청과 완료·닫기). 켜지 않은 세션은 null.
    FileEventSnapshot? FileEvents => null;

    /// 이 세션이 이벤트를 잃은 초와 그 초의 증가분.
    IReadOnlyDictionary<long, long> LostSeconds => new Dictionary<long, long>();

    /// 원시 기록을 이 시점의 내용으로 확정합니다 (세션은 디스크 읽기 관찰을 계속).
    void FreezeRawRecords();

    /// 이 세션은 등록 실행 파일의 시작을 서비스가 감지한 직후에 열렸습니다: 그 시작 (세션 관찰 시작 전이라 0) 을 집계의 실행 파일 시작 시각에 넣습니다.
    void NoteTriggerStart() { }

    /// 세션을 멈추고 모은 기록을 돌려줍니다.
    IReadOnlyList<TraceRecord> Stop();

    /// 진단 플레이가 끝난 시각을 기록해, 그 뒤에 완료된 디스크 요청은 수집 결과에서 뺍니다.
    void StopObservationAt(DateTimeOffset endedAtUtc, long endedAtTick, string reason) { }

    /// 읽기 수집 구간을 닫습니다 (세션은 게임 끝까지 유지). 구간이 받은 읽기 집계를 돌려줍니다.
    WindowStats PauseWindow();

    /// 닫아 둔 읽기 수집 구간을 다시 엽니다.
    void ResumeWindow();
}

/// 플레이 기록 세션과 자동 추적·진단 파일을 연결하는 고유 식별자입니다.
public sealed record PlayIdentity(string SessionId, PlayOrigin Origin, string FileStem, long? EndedAtTick = null);

/// 드라이브에서 자동 모드가 할 수 있는 일. 시스템 볼륨이 회전 디스크면 읽기 전용 경로 (발견·추적·예열) 만 허용하고 재배치·SSD 보조 저장은 거절합니다.
/// 시스템 볼륨이 SSD 이거나 종류를 모르면 전부 거절, 시스템 볼륨 밖은 HDD 로 확인된 때만 전부 허용합니다.
public sealed record DriveCapabilities(bool CanDiscover, bool CanPrewarm, bool CanRelocate, bool CanTier, bool IsSystem, bool IsRotational)
{
    /// 시스템 HDD 게임의 auto_status detail.
    public const string PrewarmOnly = "prewarm only (system drive)";

    /// 재배치를 거절하는 이유, 재배치해도 되면 null.
    public string? Reason { get; init; }

    /// 예열을 거절하는 이유, 예열해도 되면 null.
    public string? PrewarmRefusal => CanPrewarm ? null : Reason;

    public static DriveCapabilities Of(string originRoot, string systemDrive, Func<string, bool?> isHdd)
    {
        string letter = PlanFile.SplitDrive(originRoot).ToUpperInvariant();
        bool system = string.Equals(letter, systemDrive, StringComparison.OrdinalIgnoreCase);
        bool? hdd = isHdd(letter);
        bool rotational = hdd == true; // 발견·추적·예열은 HDD 로 확인된 드라이브에서만 (시스템 볼륨이어도), 재배치·티어는 시스템 볼륨 밖에서만
        bool all = rotational && !system;
        string? reason = all ? null
            : system ? (rotational ? PrewarmOnly : "system volume")
            : hdd is false ? "not an HDD" : "drive type unknown";
        return new DriveCapabilities(rotational, rotational, all, all, system, rotational) { Reason = reason };
    }
}

/// 추적을 금지하는 유효 안티치트 판정 (등록값 우선, 없으면 폴더 탐지 결과를 게임 이름별로 캐시: 루트·등록값이 바뀌면 무효). 탐지 실패 ("unknown") 는 UnknownTtl 동안만 캐시함.
public sealed class TraceBlockCache(Func<string, string?> detect, Func<DateTimeOffset>? now = null)
{
    /// 모름 결과를 다시 탐지하지 않고 쓰는 시간 (폴더를 깊이 훑는 탐지가 표본 루프에서 매번 불리지 않게 함).
    public static readonly TimeSpan UnknownTtl = TimeSpan.FromMinutes(10);

    private readonly Func<DateTimeOffset> _now = now ?? (static () => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, (string Root, string? Registered, string? Cheat, DateTimeOffset? Until)> _known = new(StringComparer.OrdinalIgnoreCase);

    public string? Of(GameSettings g)
    {
        if (AntiCheat.ForbidsTrace(g.AntiCheat))
        {
            return g.AntiCheat; // 명시된 금지값은 캐시보다 먼저 (설정이 나중에 바뀌어도 바로 반영)
        }

        if (_known.TryGetValue(g.Name, out var known) && known.Root == g.OriginRoot && known.Registered == g.AntiCheat && (known.Until is null || _now() < known.Until))
        {
            return known.Cheat;
        }

        string? found = detect(g.OriginRoot);
        string? cheat = AntiCheat.ForbidsTrace(found) ? found : null;
        _known[g.Name] = (g.OriginRoot, g.AntiCheat, cheat, found == AutoEnv.AntiCheatUnknown ? _now() + UnknownTtl : null);

        return cheat;
    }
}

/// 자동 디스크 추적과 상주 서비스 허용용 판정 결과: 허용하지 않는 종류 (없으면 null) 와, 등록값이나 탐지값에 Easy Anti-Cheat·BattlEye 의 증거가 있는지.
/// 두 번째 값은 다른 금지 증거가 함께 있어도 참으로 남습니다: 이 두 종류의 자료를 옛 경로가 쓰지 않게 하는 기준입니다.
public readonly record struct AutoTraceVerdict(string? Blocked, bool EacOrBattlEye)
{
    /// 종류 하나로 만든 판정 (테스트·단순 탐지용).
    public static AutoTraceVerdict FromKind(string? kind) =>
        new(kind is not null && LauncherScan.IsScopedReadBlocked(kind) ? kind : null, kind is "eac" or "battleye");
}

/// 자동 디스크 추적과 상주 서비스 허용용 판정 (등록값과 폴더·Riot 탐지값을 모두 봄). 게임 이름별로 캐시하고, 루트·등록값·실행 파일 이름이 바뀌거나 Refresh 를 부르면 다시 탐지합니다.
public sealed class ScopedReadBlockCache(Func<GameSettings, AutoTraceVerdict> detect, Func<DateTimeOffset>? now = null)
{
    private readonly Func<DateTimeOffset> _now = now ?? (static () => DateTimeOffset.UtcNow);
    private readonly ConcurrentDictionary<string, (string Root, string? Registered, string Exes, AutoTraceVerdict Verdict, DateTimeOffset? Until)> _known = new(StringComparer.OrdinalIgnoreCase);

    /// 허용하지 않는 종류 (없으면 null). 등록값이 이미 금지이면 탐지 없이 그 값.
    public string? Of(GameSettings game)
    {
        if (IsBlocked(game.AntiCheat))
        {
            return game.AntiCheat;
        }

        return VerdictFor(game).Blocked;
    }

    /// 등록값이나 탐지값에 Easy Anti-Cheat·BattlEye 의 증거가 있는가 (다른 금지 증거가 함께 있어도 참).
    public bool HasEacOrBattlEye(GameSettings game) => game.AntiCheat is "eac" or "battleye" || VerdictFor(game).EacOrBattlEye;

    /// 캐시를 버리고 다시 탐지합니다. 이전 판정이 있었고 허용 여부나 증거가 바뀌었으면 true.
    public bool Refresh(GameSettings game)
    {
        bool had = _known.TryGetValue(game.Name, out var before);
        AutoTraceVerdict current = Detect(game, out bool unknown);
        _known[game.Name] = (game.OriginRoot, game.AntiCheat, ExesKey(game), current, unknown ? _now() + TraceBlockCache.UnknownTtl : null);

        return had && (before.Verdict != current || unknown);
    }

    /// 캐시된 (없으면 새로 탐지한) 판정 전체.
    public AutoTraceVerdict VerdictFor(GameSettings game)
    {
        if (_known.TryGetValue(game.Name, out var known) && known.Root == game.OriginRoot && known.Registered == game.AntiCheat && known.Exes == ExesKey(game) && (known.Until is null || _now() < known.Until))
        {
            return known.Verdict;
        }

        AutoTraceVerdict verdict = Detect(game, out bool unknown);
        _known[game.Name] = (game.OriginRoot, game.AntiCheat, ExesKey(game), verdict, unknown ? _now() + TraceBlockCache.UnknownTtl : null);

        return verdict;
    }

    private AutoTraceVerdict Detect(GameSettings game, out bool unknown)
    {
        try
        {
            AutoTraceVerdict verdict = detect(game);
            unknown = verdict.Blocked == AutoEnv.AntiCheatUnknown; // 모름은 UnknownTtl 동안만 캐시함
            return verdict;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            unknown = true;
            return new AutoTraceVerdict(AutoEnv.AntiCheatUnknown, false);
        }
    }

    private static string ExesKey(GameSettings game) => string.Join('|', game.ExeNames);

    private static bool IsBlocked(string? kind) => kind is not null && LauncherScan.IsScopedReadBlocked(kind);
}

/// 자동 모드가 바깥 세계에 닿는 곳 전부 (프로세스·디스크·CPU·전원, 런처 목록, 추적 세션, 계획·재배치). 테스트는 가짜로 바꿉니다.
public sealed class AutoEnv
{
    /// 수동 수집 (aster trace --live 의 기본 세션 이름) 과 겹치지 않는 이름.
    public const string TraceSessionName = "AsterCacheAutoTrace";

    /// 자동 모드가 여는 ETW 세션 이름. 디스크 진단도 같은 세션을 씁니다.
    public static IReadOnlyList<string> TraceSessionNames { get; } = [TraceSessionName];

    /// 서비스 시작 때 남은 세션을 끄는 동작. 테스트에서는 가짜 함수로 바꿉니다.
    public Func<string, bool> StopStaleTraceSession { get; init; } = static _ => false;
    private const int MinBatteryPercent = 50; // 배터리가 이만큼 남았을 때만 큰 디스크 쓰기를 시작함

    public required Func<DateTimeOffset> Now { get; init; }

    /// Stopwatch 틱: 세션 안 경과 판정 (회복 대기) 이 시스템 시계가 튀어도 흔들리지 않게 씀. 테스트는 가짜.
    public Func<long> Ticks { get; init; } = System.Diagnostics.Stopwatch.GetTimestamp;

    public required Func<IReadOnlyList<DiscoveredGame>> Scan { get; init; }

    /// 폴더가 게임처럼 보이는가 (휴리스틱 등록 전 확인: 큰 파일이나 런처 매니페스트 흔적). 테스트 기본값은 항상 참.
    public Func<string, bool> LooksLikeGame { get; init; } = _ => true;

    /// 경로 (`<폴더>\.git`) 가 있는가 (속성 조회 한 번): 폴더 (저장소) 이거나 파일 (작업 트리) 이면 true, 없음이 확인되면 false, 접근 거부·입출력 오류 등이면 null (모름). 테스트 기본값은 항상 false.
    public Func<string, bool?> GitMarker { get; init; } = _ => false;

    internal static bool? ReadGitMarker(string path)
    {
        try
        {
            File.GetAttributes(path);
            return true;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// 설치 폴더 아래의 exe 와 크기 (제거 목록 exe 재평가, exe 지문). 읽을 수 없으면 빈 목록, 테스트 기본값도 빈 목록.
    public Func<string, IReadOnlyList<(string Path, long Size)>> ExeFiles { get; init; } = _ => [];

    /// 작은 텍스트 파일 (Steam appmanifest) 의 내용. 없거나 읽을 수 없으면 null, 테스트 기본값도 null.
    public Func<string, string?> ReadText { get; init; } = _ => null;

    private static string? ReadSmallText(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length <= 1 << 20 ? File.ReadAllText(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// 'X:' 의 볼륨 레이블 (읽지 못하면 "").
    public required Func<string, string> VolumeLabel { get; init; }

    /// 'X:' 가 HDD 인가 (true), SSD (false), 모르면 null.
    public required Func<string, bool?> IsHdd { get; init; }

    /// 'X:' 의 디스크 종류를 모르거나 USB 버스인가 (자동 재배치 동시 수 규칙). 테스트 기본값은 참.
    public Func<string, bool> IsSlowBus { get; init; } = _ => true;

    /// 'X:' 가 SMR 로 보이는 HDD 인가 (TRIM 을 받는 HDD 는 추정일 뿐). 테스트 기본값은 거짓.
    public Func<string, bool> IsSmr { get; init; } = _ => false;

    public required Func<IReadOnlyList<int>> Pids { get; init; }

    public required Func<int, string?> ImagePath { get; init; }

    /// 프로세스가 읽은 누적 바이트, 열 수 없으면 null.
    public required Func<int, long?> ReadBytes { get; init; }

    /// 폴더 이름들로 짐작한 안티치트 ("eac" 등), 모르면 null.
    public required Func<string, string?> AntiCheatOf { get; init; }

    /// 자동 추적·상주 판정용. 폴더의 모든 흔적 가운데 가장 제한적인 종류를 돌려줍니다.
    public Func<GameSettings, AutoTraceVerdict> AutoTraceVerdictOf { get; init; } = g => DetectAutoTraceVerdict(g);

    /// 이 게임 폴더 아래에서 도는 프로세스의 PID (게임 exe 가 자식 프로세스를 실행하는 경우를 포함, 이 서비스는 제외). 테스트 기본값은 없음.

    /// 이 게임이 실행 중이라고 판정한 프로세스를 "이름(pid) 경로" 로 최대 3개 ("; " 로 이음), 없으면 null (건너뜀 사유 로그용). 테스트 기본값은 없음.
    public Func<GameSettings, string?> DescribeBlockers { get; init; } = _ => null;

    /// 물리 RAM 전체 (바이트).
    public required Func<long> PhysicalRamBytes { get; init; }

    public required string WindowsDir { get; init; }

    /// 시스템(Windows) 볼륨의 드라이브 ("C:"). 자동 모드는 이 볼륨의 게임을 등록·추적·재배치하지 않습니다.
    public required string SystemDrive { get; init; }

    public required string ServiceDir { get; init; }

    public required Func<string, bool> FileExists { get; init; }

    /// 폴더가 있는가 (드라이브가 분리되면 거짓). 테스트 기본값은 항상 참.
    public Func<string, bool> DirectoryExists { get; init; } = _ => true;

    /// run 파일 하나의 읽기량 (바이트, 행 길이 합), 읽을 수 없으면 null (유효 회차로 셈). 테스트 기본값은 null.
    public Func<string, long?> RunReadBytes { get; init; } = _ => null;

    /// 단계 색인을 얻으려는 추가 추적을 이미 시도한 횟수 (원시 추적 기록 경로 기준). 테스트 기본값은 0.
    public Func<string, int> StageIndexTries { get; init; } = _ => 0;

    /// 저장된 로드 구간 목록이 만들어진 시작 시각 있는 플레이 수 (원시 추적 기록 경로 기준, 목록이 없거나 못 읽으면 0). 테스트 기본값은 충분함 (MinTimedPlays).
    public Func<string, int> LoadListTimedPlays { get; init; } = _ => AutoTracer.MinTimedPlays;

    /// 로드 구간 목록을 보강하려 한 추가 추적 횟수 (원시 추적 기록 경로 기준). 테스트 기본값은 0.
    public Func<string, int> LoadListTries { get; init; } = _ => 0;

    /// 디스크 읽기 집계를 얻으려 한 추가 추적 횟수 (원시 추적 기록 경로 기준). 테스트 기본값은 0.
    public Func<string, int?> IoSummaryTries { get; init; } = _ => 0;

    /// 곁 파일을 읽을 수 있고 짝 원시 파일 지문이 맞으면 집계를 돌려줍니다. 세 번째는 단독 집계 여부.
    public Func<string, string, bool, IoSummary?> ReadIoSummary { get; init; } = (_, _, _) => null;

    public Action<string, int> WriteIoSummaryTries { get; init; } = IoSummaryStore.WriteTried;

    /// (요청 표, 집계 루트, 취소) → 끝난 뒤 게임 폴더의 파일 배치로 바꾼 집계. 취소되거나 못 만들면 null. 테스트 기본값은 null.
    public Func<IoRequestSnapshot, IReadOnlyCollection<string>, CancellationToken, IoSummary?> BuildIoSummary { get; init; } = (_, _, _) => null;

    /// 집계와 읽기별 매핑 표를 같은 파일 배치 조회에서 만듭니다. 테스트용 기본값은 null입니다.
    public Func<IoRequestSnapshot, IReadOnlyCollection<string>, CancellationToken, IoLayoutScan.DetailedResult?>? BuildIoSummaryWithLayout { get; init; }

    /// 회차별 읽기 로그 저장. 부가 파일이므로 AutoTracer 가 예외를 기록하고 기존 산출물 저장은 이미 끝난 뒤입니다. 게시하면 true.
    public PerReadLogWriter WritePerReadDiskLog { get; init; } = PerReadDiskReadLogStore.WriteForRun;

    /// 진단 회차의 읽기 로그 임시 파일 작성기. 최종 이동과 보존 정리는 AutoTracer 가 함께 처리합니다.
    public PerReadStageWriter StagePerReadDiskLog { get; init; } = (path, reads, sessionId, origin, roots, layout, eventsLost, isServiceRead, cancellationToken) =>
        eventsLost is { } lost
            ? PerReadDiskReadLogStore.StageForPlay(path, reads, sessionId, origin, roots, layout, lost, isServiceRead, cancellationToken)
            : PerReadDiskReadLogStore.StageForPlay(path, reads, sessionId, origin, roots, layout, cancellationToken);

    /// 그 게임의 지금 플레이 기록 세션 시작 (UTC 와 틱). 플레이 기록이 연결하며, 없거나 세션이 없으면 null (추적을 연 시각을 원점으로 씀).
    public Func<string, PlayOrigin?>? PlayOriginOf { get; set; }

    /// 현재 플레이의 고유 식별자와 초 단위 기록이 실제로 택한 파일 이름 줄기.
    public Func<string, PlayIdentity?>? PlayIdentityOf { get; set; }

    /// 읽기별 기록을 쓰는 함수: 바꿔 끼우기 직전에 mayPublish 를 다시 확인해 거짓이면 게시하지 않고 false 를 돌려줍니다.
    public delegate bool PerReadLogWriter(string runPath, PerReadDiskReadSnapshot reads, string sessionId, PlayOrigin origin,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, Func<bool> mayPublish);

    public delegate bool PerReadStageWriter(string path, PerReadDiskReadSnapshot reads, string sessionId, PlayOrigin origin,
        IReadOnlyCollection<string> allowedRoots, IoReadLayout? layout, long? eventsLost,
        Func<string, long, long, long, bool>? isServiceRead, CancellationToken cancellationToken);

    /// 원시 추적 기록의 병합 결과 지문 (블록 집합·순서 해시), 읽을 수 없으면 null. 테스트 기본값은 null.
    public Func<string, string?> TraceFingerprint { get; init; } = _ => null;

    /// 추적 기록을 만들 수 없는 게임의 엔진 프로필 구간 (게임, 예산 바이트 → 우선순위 순 이벤트), 프로필이 없으면 빈 목록. 계획이 추적 기록 뒤에 보충으로 더합니다. 테스트 기본값은 빈 목록.
    public Func<GameSettings, long, IReadOnlyList<TraceEvent>> ProfileEvents { get; init; } = (_, _) => [];

    /// 파일의 마지막 수정 시각 (UTC), 없으면 null. 원시 추적 기록이 마지막 예열보다 새로운지 보는 데 씁니다.
    public Func<string, DateTimeOffset?> FileWriteTime { get; init; } = _ => null;

    /// 파일의 파일 참조 번호 (속성만 읽는 열기, 열지 못하면 null) 와 볼륨 (예: "D:") 의 변경 저널에서 찾는 파일들의 기록 (못 읽으면 null): 게임이 쓰는 파일이 줄어든 적이 있는지 가리는 근거입니다. 테스트 기본값은 모름.
    public Func<string, ulong?> FileReference { get; init; } = _ => null;

    public Func<string, IReadOnlySet<ulong>, CancellationToken, UsnRead?> ReadUsn { get; init; } = (_, _, _) => null;

    /// 게임의 끝난 플레이 구간들 (플레이 기록, 오래된 순): 변경 저널 기록을 플레이에 맞추는 데 씁니다. 테스트 기본값은 없음.
    public Func<string, IReadOnlyList<SessionSpan>> PlaySessions { get; init; } = _ => [];

    /// 파일의 ChangeTime (UTC): 수정 시각을 되돌려도 따라 돌아가지 않는 시각. 열 수 없으면 null (알 수 없음). 테스트 기본값은 아주 옛 시각 (바뀌지 않음).
    public Func<string, DateTimeOffset?> ChangeTime { get; init; } = _ => DateTimeOffset.MinValue;

    /// 플레이 기록 파일을 두는 폴더 (`play_series`): 디스크 쓰기 요약을 여기에 남깁니다. 테스트 기본값은 null (남기지 않음).
    public string? SeriesDirectory { get; init; }

    /// 이름이 맞는 실행 중인 프로세스의 (PID, 읽은 누적 바이트).
    /// 자동 추적 상한에 쓸 프로세스별 읽기 누계. 조회 실패는 null이며 프로세스 핸들을 열지 않습니다.
    public required Func<IReadOnlyCollection<string>, IReadOnlyList<(int Pid, long ReadBytes)>?> GameProcesses { get; init; }

    public required Func<IReadOnlyCollection<string>, bool> AnyRunning { get; init; }

    /// 프로세스별 시스템 I/O 표본 한 번 (프로세스를 열지 않음). 한 주기의 금지 게임 확인·읽기 누계·종료 여부가 이 표본 하나를 나눠 씁니다. 못 읽거나 위임이 없으면 (테스트 기본값) 각 판정이 위의 조회로 대신함.
    public Func<IReadOnlyList<ProcessUsage>?>? SampleProcesses { get; init; }

    /// 실행 중인 프로세스 이름 전체와 목록이 끝까지 열거됐는지 (한 번의 스냅샷). 없으면 AnyRunning 으로 대신합니다. 동시 실행 검사가 씁니다.
    public Func<(IReadOnlySet<string> Names, bool Complete)?>? ProcessNamesChecked { get; init; }

    /// (게임 exe 이름들, 선행 읽기 알림 또는 null) → ETW 세션. 알림이 있으면 읽기·열기를 실시간으로 알리고 세션 버퍼를 짧은 간격으로 내려 보냅니다.
    public required Func<IReadOnlyCollection<string>, LiveListener?, IReadOnlyCollection<string>?, DiskRequestRing?, bool, IAutoTrace> StartTrace { get; init; }

    /// 게임 이름별 디스크 요청 링 버퍼: 추적 세션이 열 때 만들고 (StartTrace 에 넘김) 플레이 기록이 긴 프레임에 걸친 요청을 찾는 데 씁니다. 테스트 기본값은 null (만들지 않음).
    public DiskRequestRegistry? DiskRequests { get; init; }

    /// 게임 루트가 놓인 물리 디스크 번호. 진단 모드는 모르면 세션을 열지 않습니다.
    public Func<IReadOnlyCollection<string>, IReadOnlySet<uint>?>? GameDiskNumbers { get; init; }

    /// 부트스트랩 S2: 프리페치 기록 (.pf) 으로 이 게임의 boot 추적 기록을 만듭니다. 만든 범위 수, 못 만들면 0 (이미 있거나 기록 없음). 테스트 기본값은 0.
    public Func<GameSettings, int> PrefetchBoot { get; init; } = _ => 0;

    /// boot 추적 파일의 "source" 표시 (프리페치 기록으로 만든 것이면 "prefetch"), 없으면 null. 테스트 기본값은 null.
    public Func<string, string?> TraceSource { get; init; } = _ => null;

    public required Func<IEnumerable<TraceEvent>, List<TraceEvent>> Canonicalize { get; init; }

    public required Func<string, string, IReadOnlyList<TraceEvent>> LoadTrace { get; init; }

    /// 추적에서 알게 된 가변 파일 (경로 → 사유) 표시 파일을 읽음, 없으면 빈 목록. 테스트 기본값은 빈 목록.
    public Func<string, IReadOnlyDictionary<string, string>> LoadVolatile { get; init; } = _ => new Dictionary<string, string>();

    /// (세션, 원점 루트, 재배치 영역 MiB) → 계획 (재배치 영역 시작 미정).
    public required Func<IReadOnlyList<IReadOnlyList<TraceEvent>>, string, long, PlanFile> MakePlan { get; init; }

    /// (세션, 원점 루트, 재배치 영역 MiB, 재배치 영역 시작 LCN) → 그 자리에 재배치 영역을 두고 만든 계획 (제자리·겹침을 계산에 넣음). 없으면 이전 재배치 영역 시작을 쓰지 않고 MakePlan 만 씁니다.
    public Func<IReadOnlyList<IReadOnlyList<TraceEvent>>, string, long, long, long, PlanFile>? MakePlanAt { get; init; }

    /// (세션, 원점 루트, 재배치 영역 MiB, 파일 단위 배치가 쓸 수 있는 길이 MiB, 파일 단위로 놓을 파일 크기 상한 (바이트, 하루 예산이 없으면 long.MaxValue), 재배치 영역 시작 LCN 또는 null, 이미 쓰던 클러스터) → 파일 단위 배치 계획 (파일 전체를 한 조각으로 zone 에).
    /// 없으면 (테스트 기본값) 설정이 파일 단위 방식이어도 범위 계획을 만듭니다.
    public Func<IReadOnlyList<IReadOnlyList<TraceEvent>>, string, long, long, long, long?, long, PlanFile>? MakePlanWhole { get; init; }

    /// (게임, 새 활성 계획, 옛 계획들) → 저널을 보관하고 활성 계획을 새 계획으로 바꿈 (저널은 되돌리기 기록으로 남음). 예전 범위 계획에서 파일 단위 계획으로 넘어가는 이행이 씁니다. 없으면 (테스트 기본값) 이행하지 않음.
    public Action<GameSettings, PlanFile, IReadOnlyList<PlanFile>>? SwitchPlan { get; init; }

    public required Action<PlanFile, IReadOnlyList<IReadOnlyList<TraceEvent>>, string> SavePlan { get; init; }

    public required Func<string, PlanFile> LoadPlan { get; init; }

    public required Func<string, string> RealPath { get; init; }

    /// 파일의 현재 [크기, 수정 시각] (계획의 지문과 같은 기준).
    public required Func<string, Fingerprint> Stat { get; init; }

    public required Func<GameSettings, PlanFile, ApplyOptions, CancellationToken, ApplyReport> Apply { get; init; }

    /// 게임 저널의 현재 줄 수 (저널이 없으면 0). 자동 적용이 시작 전의 줄 수를 기억해 두었다가 실패하면 그 뒤 줄만 되돌립니다.
    public required Func<GameSettings, int> JournalRows { get; init; }

    /// 끝난 게임 저널을 옆으로 옮겨 보관하고 그 경로를 돌려줍니다 (저널이 없으면 null). 새 계획은 다른 저널 header 를 쓰기 때문입니다.
    public Func<GameSettings, string?> ArchiveJournal { get; init; } = _ => null;

    /// 이 게임의 계획 폴더·저널 폴더 잠금을 잡아 돌려줍니다 (활성 계획·그 형제 파일·저널을 바꾸는 한 게임 단위 구간 전체를 감쌈, 같은 스레드의 안쪽 호출은 재진입). 못 잡으면 null (보류). 테스트 기본값은 항상 잡힘.
    public Func<GameSettings, IDisposable?> Lock { get; init; } = _ => NoGate.Instance;

    /// 같은 볼륨의 다른 게임 계획이 아직 쓸 재배치 영역 범위 (ZoneReservations.Collect). 자동 재배치 영역과 재배치 영역 재사용은 이 범위를 피함. 테스트 기본값은 없음.
    public Func<GameSettings, IReadOnlyList<(long Lcn, long Clusters)>> Reserved { get; init; } = _ => [];

    /// (게임, 후보 계획, 옛 계획들, 선읽기 파일을 다시 쓸 세션 또는 null) → 부분 적용된 이전 목표를 지키는 잔여 재계획으로 활성 계획을 바꾼 결과 (저널은 보관, 삭제하지 않음). 없으면 (테스트 기본값) 기존 흐름.
    public Func<GameSettings, PlanFile, IReadOnlyList<PlanFile>, IReadOnlyList<IReadOnlyList<TraceEvent>>?, PlanFile>? ReplanResidual { get; init; }

    /// 중단된 계획 교체가 있으면 끝까지 진행합니다 (없으면 null). 읽기·보관 실패는 예외로 올라옴.
    public Func<GameSettings, SwitchResult?> ResumeSwitch { get; init; } = _ => null;

    /// 활성 계획 아래 저널에서 done 으로 끝난 클러스터의 합 (다른 계획의 저널이면 0): 서비스가 이미 놓은 조각의 양을 반복 판정에 씁니다.
    public Func<GameSettings, PlanFile, long> JournalDoneClusters { get; init; } = (_, _) => 0;

    /// 게임 저널 header 의 plan_sha (저널에 행이 없으면 null). 활성 계획과 맞는지 시작 복구가 대조합니다.
    public Func<GameSettings, string?> JournalPlanSha { get; init; } = _ => null;

    /// 저널에 아직 검증하지 못한 이동 표본(미룬 SHA 검증)이 남았는가. 이동이 끝난 뒤에도 남을 수 있어, 남았으면 완료로 확정하기 전에 검증을 한 번 더 돌립니다.
    public Func<GameSettings, bool> HasPendingVerification { get; init; } = _ => false;

    /// (원본, 새 이름) 파일 이동, 이미 있으면 덮어씀. 낡은 추적 기록·계획을 .stale 로 치우는 데 씁니다.
    public Action<string, string> MoveAside { get; init; } = (_, _) => { };

    /// 추적 파일에 나오는 경로 (중복 없이), 읽을 수 없으면 예외. 계획 지문이 없는 경로가 업데이트로 바뀌었는지 보는 데 씁니다. 테스트 기본값은 빈 목록.
    public Func<string, IReadOnlyCollection<string>> TracePaths { get; init; } = _ => [];

    /// 추적 파일의 원본 행 (없어진 파일 걸러내기·잘라내기·길이 검사 없음), 읽을 수 없으면 예외. 업데이트로 바뀐 바이트 비율을 원래 길이로 세는 데 씁니다. 테스트 기본값은 빈 목록.
    public Func<string, IReadOnlyList<TraceEvent>> TraceRows { get; init; } = _ => [];

    /// 게임 업데이트로 바뀐 파일(들)의 범위만 추적 기록 (병합본·run 파일) 와 예열 목록에서 빼고 다음 플레이를 다시 학습하게 표시합니다 (AutoTracer.DropChanged). 원본은 .stale 로 복사해 둠. 테스트 기본값은 아무 일도 하지 않음.
    public Action<GameSettings, IReadOnlySet<string>> DropChanged { get; init; } = (_, _) => { };

    /// 파일의 수정 시각을 지금으로 바꿉니다 (되살린 계획이 추적 기록보다 새롭게 보이도록).
    public Action<string> Touch { get; init; } = _ => { };

    /// (게임, 건너뛸 앞쪽 저널 줄 수, 취소) → 저널의 그 뒤 줄만 되돌린 결과, 저널이 없으면 null.
    public required Func<GameSettings, int, CancellationToken, RevertReport?> Revert { get; init; }

    public required Func<string, IReadOnlyList<Extent>?> Extents { get; init; }

    /// 적용이 건너뛰는 파일 (스파스·압축·암호화 …): 배치 판정에서 남은 이동으로 세지 않음. 테스트 기본값은 없음.
    public Func<string, bool> Unmovable { get; init; } = _ => false;

    /// 스파스 속성인가: 계획이 할당 기준값을 모르는 스파스 파일은 배치 검사에서 뺌.
    public Func<string, bool> IsSparse { get; init; } = _ => false;

    /// 'X:' → 볼륨 할당 비트맵, 읽지 못하면 (관리자 아님·I/O 오류) null. 재배치 영역 확장 계획이 덧붙일 구간이 비어 있는지 미리 보는 데 씁니다. 테스트 기본값은 null (확인 불가).
    public Func<string, VolumeBitmap?> Bitmap { get; init; } = _ => null;

    /// 'X:' 디스크 처리량 (바이트/초), 읽지 못하면 null.
    public required Func<string, double?> DiskBytesPerSecond { get; init; }

    /// 취소되면 false를 돌려주는 제한 대기.
    public Func<TimeSpan, CancellationToken, bool> Wait { get; init; } = static (duration, token) => !token.WaitHandle.WaitOne(duration);

    /// ('X:', LCN, 회차 세션) → 그 자리의 비버퍼드 순차 읽기 속도 (MB/s, 서로 떨어진 3 구간의 중앙값), 못 재면 null. 읽기량·시간·취소는 세션이 정함 (회차 192 MiB·10 s, 재배치 영역 + 참조면 구간당 32 MiB). 서비스 전용, 테스트는 가짜 (기본: 못 잼).
    public Func<string, long, ProbeRound, double?> ProbeMbps { get; init; } = (_, _, _) => null;

    /// 'X:' → 표본 한 칸 (64 MiB) 의 LCN 수. 회복 표본이 이만큼씩 옮겨 읽음 (0 이면 회전 없음, 테스트 기본값).
    public Func<string, long> ProbeStepLcn { get; init; } = _ => 0;

    /// ('X:', 재배치 영역 시작 LCN) → (그 재배치 영역 앞쪽이 이미 할당됐는가, 재배치 영역에서 4 GiB 뒤에 가장 가까운 할당된 기준 구간의 LCN), 비트맵을 못 읽으면 null. 테스트 기본값은 null.
    public Func<string, long, CancellationToken, (bool ZoneAllocated, long? ReferenceLcn)?> LocateProbeSpots { get; init; } = (_, _, _) => null;

    /// 두 드라이브 ('X:' 또는 그 아래 경로) 가 같은 물리 디스크인가. 모르면 참 (보수적). 테스트 기본값은 드라이브 문자 비교.
    public Func<string, string, bool> SameDisk { get; init; } = SameLetter;

    /// SameDisk 의 테스트·기본 구현: 드라이브 문자가 같은가.
    public static bool SameLetter(string a, string b) => string.Equals(PlanFile.SplitDrive(a), PlanFile.SplitDrive(b), StringComparison.OrdinalIgnoreCase);

    /// 'X:' 와 같은 물리 디스크 (SameDisk) 에 설치된 등록 게임이 지금 실행 중인가. 설정을 아는 AutoMode 가 연결하며, 연결 전·테스트 기본값은 null (판정 못 함: DriveRecovery 는 보호 중으로, 적중률 측정은 게임 없음으로 봄).
    public Func<string, bool>? GameRunningOnDisk { get; set; }

    /// 직전 호출 뒤의 전체 CPU 사용률 (%), 처음이거나 읽지 못하면 null.
    public required Func<double?> CpuPercent { get; init; }

    /// 전원이 AC 이거나 배터리가 충분한가.
    public required Func<bool> PowerOk { get; init; }

    /// 예약 드라이브 최적화 (defrag.exe) 가 실행 중이라 재배치를 미뤄야 하는가 (DriveOptimization). 테스트 기본값은 미루지 않음.
    public Func<bool> DriveOptimizing { get; init; } = () => false;

    /// SSD 보조 저장 (선택 기능) 의 엔진. 테스트 기본값은 null (건드리지 않음).
    public TierEngine? Tier { get; init; }

    private sealed class NoGate : IDisposable
    {
        public static readonly NoGate Instance = new();

        public void Dispose()
        {
        }
    }

    private TraceBlockCache? _traceBlocks;
    private ScopedReadBlockCache? _scopedReadBlocks;

    /// 게임의 유효 추적 금지 안티치트 (없으면 null): 등록값이 금지값이면 그것, 아니면 폴더 이름으로 탐지한 결과 (AntiCheatOf, 루트·등록값 키로 캐시, 모름은 캐시하지 않고 "unknown" 으로 돌려줌).
    public string? TraceBlocker(GameSettings g) => LazyInitializer.EnsureInitialized(ref _traceBlocks, () => new TraceBlockCache(AntiCheatOf)).Of(g);

    /// 자동 디스크 추적과 상주 서비스의 게임 시작 시 접근·매핑 유지를 막는 안티치트 종류.
    public string? AutoTraceBlocker(GameSettings g) => ScopedBlocks.Of(g);

    /// 등록값이나 탐지값에 Easy Anti-Cheat·BattlEye 의 증거가 있는 게임인가: 이 게임의 자동 추적 자료를 옛 경로 (배치 계획·단계·시작 스트림 등) 가 입력으로 쓰지 않습니다. 더 엄한 증거가 함께 있어도 참입니다.
    public bool IsAutoTraceScopedKind(GameSettings g) => ScopedBlocks.HasEacOrBattlEye(g);

    /// 판정 캐시를 버리고 다시 탐지합니다. 결과가 바뀌었으면 AutoTraceVerdictChanged 를 부릅니다 (계획 파일을 곧바로 다시 만들게).
    public void RefreshAutoTraceVerdict(GameSettings g)
    {
        if (ScopedBlocks.Refresh(g))
        {
            AutoTraceVerdictChanged?.Invoke();
        }
    }

    /// 새로 탐지해 캐시에 넣고 돌려줍니다 (계획 파일을 처음부터 만들 때: 서비스의 판정 캐시도 같은 때에 새로 맞춤). 바뀌었으면 알리지 않음 (호출한 쪽이 이미 새로 만드는 중).
    public AutoTraceVerdict DetectAutoTraceVerdictFresh(GameSettings g)
    {
        _ = ScopedBlocks.Refresh(g);
        return ScopedBlocks.VerdictFor(g);
    }

    /// 자동 추적 판정이 바뀌었을 때 부릅니다 (서비스가 계획 파일 다시 만들기를 잇습니다).
    public Action? AutoTraceVerdictChanged { get; set; }

    private ScopedReadBlockCache ScopedBlocks => LazyInitializer.EnsureInitialized(ref _scopedReadBlocks, () => new ScopedReadBlockCache(AutoTraceVerdictOf))!;

    /// 자동 모드가 이 설치 루트에 할 수 있는 일 (HDD 로 확인된 시스템 볼륨 밖은 전부, 회전 디스크인 시스템 볼륨은 발견·예열만).
    public DriveCapabilities Capabilities(string originRoot) => DriveCapabilities.Of(originRoot, SystemDrive, IsHdd);

    /// log 가 있으면 재배치의 이동·검증 읽기에 낮은 I/O 우선순위 힌트를 붙입니다 (자동 모드는 사용자 PC 를 덜 방해해야 함).
    public static AutoEnv Create(string journalDir, ILog? log = null, DiskRequestRegistry? diskRequests = null, Func<bool>? recordFileEvents = null)
    {
        recordFileEvents ??= () => false;
        var cpu = new CpuLoad();
        var antiCheatLogged = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        bool ShouldLogAntiCheat(string game, string result) => antiCheatLogged.TryAdd($"{game}\0{result}", 0);
        return new AutoEnv
        {
            Now = () => DateTimeOffset.UtcNow,
            Scan = () => LauncherScan.Scan(),
            LooksLikeGame = dir => LauncherScan.LooksLikeGame(dir),
            GitMarker = ReadGitMarker,
            ExeFiles = dir => LauncherScan.InstalledExes(dir),
            ReadText = ReadSmallText,
            VolumeLabel = VolumeInfo.Label,
            IsHdd = letter => DiskInfo.Query(letter).IncursSeekPenalty,
            SameDisk = VolumeDisks.SameDisk,
            IsSlowBus = letter => DiskInfo.Query(letter) is var d && (d.IncursSeekPenalty is null || d.BusType == DiskInfo.BusTypeUsb),
            IsSmr = letter => DiskInfo.Query(letter) is var d && DiskInfo.Kind(d.IncursSeekPenalty, d.Trim) == "HDD (looks like SMR)",
            Pids = ProcessSnapshot.Pids,
            ImagePath = ProcessSnapshot.ImagePath,
            ReadBytes = ProcessSnapshot.ReadBytes,
            AntiCheatOf = dir => DetectAntiCheat(dir, log: log, shouldLog: ShouldLogAntiCheat),
            AutoTraceVerdictOf = g => DetectAutoTraceVerdict(g, log: log, shouldLog: (_, result) => ShouldLogAntiCheat(g.OriginRoot, result)),
            DescribeBlockers = DispatchEnv.DescribeBlockers,
            PhysicalRamBytes = SystemMemory.TotalBytes,
            WindowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            SystemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))![..2].ToUpperInvariant(),
            ServiceDir = AppContext.BaseDirectory,
            FileExists = File.Exists,
            RunReadBytes = AutoTracer.RunReadBytes,
            StageIndexTries = TraceStageIndex.ReadTried,
            IoSummaryTries = IoSummaryStore.ReadTriedOrNull,
            LoadListTries = LoadRefillStore.ReadTried,
            LoadListTimedPlays = raw => LoadRefillStore.Read(LoadRefillStore.PathFor(raw))?.Plays ?? 0,
            ReadIoSummary = (sidecar, raw, standalone) => File.Exists(sidecar) && File.Exists(raw)
                ? (standalone ? IoSummaryStore.ReadStandaloneForRaw(sidecar, raw) : IoSummaryStore.ReadForRun(raw))
                : null,
            WriteIoSummaryTries = IoSummaryStore.WriteTried,
            BuildIoSummary = (snapshot, roots, ct) =>
            {
                ThreadIoPriority.TrySet(IoPriority.Low); // 배치 조회가 게임 폴더 디스크를 경쟁하지 않게 (호출 스레드는 전용 낮은 우선순위 스레드)
                return IoLayoutScan.Build(snapshot, roots, ct);
            },
            BuildIoSummaryWithLayout = (snapshot, roots, ct) =>
            {
                ThreadIoPriority.TrySet(IoPriority.Low);
                return IoLayoutScan.BuildDetailed(snapshot, roots, ct);
            },
            WritePerReadDiskLog = (runPath, reads, session, origin, roots, layout, mayPublish) =>
            {
                ThreadIoPriority.TrySet(IoPriority.Low); // 쓰기 스레드 전용: 배치 조회와 같이 낮은 I/O 우선순위
                return PerReadDiskReadLogStore.WriteForRun(runPath, reads, session, origin, roots, layout, mayPublish);
            },
            TraceFingerprint = AutoTracer.TraceFingerprint,
            ProfileEvents = (g, budget) => PlanGuards.Inside(g.OriginRoot, g.AllowedRoots, RealPaths.Real) ? ProfileSupplement.EventsFor(g.OriginRoot, g.ExeNames, budget, RealPaths.Resolve) : [],
            DirectoryExists = Directory.Exists,
            FileWriteTime = path => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null,
            PlaySessions = game => PlaySessionList.Read(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(journalDir)) ?? string.Empty, "play_samples.json"), game),
            GameDiskNumbers = roots =>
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
            },
            SeriesDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(journalDir)) ?? string.Empty, "play_series"),
            FileReference = UsnJournal.FileReference,
            ReadUsn = (volume, frns, ct) =>
            {
                bool low = ThreadIoPriority.TrySet(IoPriority.Low); // 저널을 읽는 동안만 낮은 I/O 우선순위
                try
                {
                    return UsnJournal.Read(volume, frns, UsnJournal.DefaultBudget, UsnJournal.DefaultMaxBytes, ct);
                }
                finally
                {
                    if (low)
                    {
                        _ = ThreadIoPriority.TrySet(IoPriority.Normal);
                    }
                }
            },
            ChangeTime = AsterCache.Windows.FileTimes.ChangeTimeOf,
            GameProcesses = ProcessSnapshot.ReadCountersWithoutOpeningProcesses,
            AnyRunning = exes => ProcessSnapshot.IsRunning(exes),
            SampleProcesses = ProcessSnapshot.UsageWithoutOpeningProcesses,
            ProcessNamesChecked = () => ProcessSnapshot.NamesChecked(),
            StartTrace = (exes, listener, roots, ring, diskReadLogOnly) =>
            {
                string? fileEventPath = diskReadLogOnly && recordFileEvents() ? SpillPath(journalDir, roots, "fileio") : null;
                return new LiveAutoTrace(LiveSession.Start(
                    exes, TraceSessionName, restartExisting: true, listener: listener,
                    flushInterval: diskReadLogOnly ? LiveSession.DiskReadLogFlushInterval : listener is null ? null : EtwProcessWatcher.FlushInterval,
                    log: log, ioSummaryRoots: roots, requestRing: ring,
                    bufferMB: fileEventPath is not null ? LiveSession.FileEventLogBufferMB : diskReadLogOnly ? LiveSession.DiskReadLogBufferMB : LiveSession.DefaultBufferMB,
                    diskReadLogOnly: diskReadLogOnly, perReadSpillPath: SpillPath(journalDir, roots, "reads"), fileEventSpillPath: fileEventPath), log, diskReadLogOnly);
            },
            StopStaleTraceSession = LiveSession.StopStale,
            DiskRequests = diskRequests,
            Canonicalize = events => TraceBuilder.CanonicalizeCase(events),
            PrefetchBoot = g => AutoTracer.BootFromPrefetch(g),
            TraceSource = AutoTracer.TraceSourceOf,
            LoadTrace = (raw, origin) => TraceLoader.LoadRanges(raw, origin, RealPaths.Resolve),
            LoadVolatile = AutoTracer.ReadVolatile,
            MakePlan = (sessions, origin, zoneMib) => MakePlanAtLcn(sessions, origin, zoneMib, null, 0),
            MakePlanAt = (sessions, origin, zoneMib, start, used) => MakePlanAtLcn(sessions, origin, zoneMib, start, used),
            MakePlanWhole = (sessions, origin, zoneMib, capacityMib, maxFileBytes, start, used) => MakePlanAtLcn(sessions, origin, zoneMib, start, used, capacityMib, maxFileBytes),
            SwitchPlan = (g, plan, olds) => ReapplyEnv.SwitchPlan(journalDir, g, plan, olds),
            SavePlan = (plan, sessions, path) =>
            {
                DataLock.RequireHeld(path); // 잠금 증표 없이는 활성 계획을 쓰지 않음
                _ = PlanOutput.Save(plan, sessions, path);
            },
            LoadPlan = PlanFile.Load,
            RealPath = RealPaths.Real,
            Stat = PlanFile.FingerprintOf,
            Apply = (g, plan, options, ct) => ReapplyEnv.RunLocked(journalDir, g, plan, options, ct, log),
            JournalRows = g => ReapplyEnv.JournalRows(journalDir, g),
            Lock = g => ReapplyEnv.Lock(journalDir, g),
            Reserved = ReapplyEnv.ReservedFor,
            ReplanResidual = (g, candidate, olds, sessions) => ReapplyEnv.ReplanResidual(journalDir, g, candidate, olds, sessions),
            ResumeSwitch = g => ReapplyEnv.ResumeSwitch(journalDir, g),
            JournalPlanSha = g => ReapplyEnv.JournalPlanSha(journalDir, g),
            JournalDoneClusters = (g, plan) => ReapplyEnv.JournalDoneClusters(journalDir, g, plan),
            HasPendingVerification = g => ReapplyEnv.HasPendingVerification(journalDir, g),
            ArchiveJournal = g => ReapplyEnv.ArchiveJournal(journalDir, g),
            MoveAside = (src, dst) =>
            {
                DataLock.RequireHeld(src);
                File.Move(src, dst, true);
            },
            TracePaths = AutoTracer.TracePaths,
            TraceRows = AutoTracer.TraceRows,
            DropChanged = (g, paths) => AutoTracer.DropChanged(g, paths, log is null ? null : message => log.Warn(message)),
            Touch = path =>
            {
                DataLock.RequireHeld(path);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            },
            Revert = (g, skipRows, ct) => ReapplyEnv.Revert(journalDir, g, skipRows, ct),
            Extents = FileLayout.RelocationExtents,
            Unmovable = FileGuards.RelocationUnmovable,
            IsSparse = p => FileGuards.IsSparse(p),
            Bitmap = ReadBitmap,
            DiskBytesPerSecond = letter => DiskActivity.BytesPerSecond(letter),
            ProbeMbps = DiskProbe.Mbps,
            ProbeStepLcn = DiskProbe.StepLcn,
            LocateProbeSpots = (letter, zone, ct) => DiskProbe.Locate(letter, zone, ct, () => DiskActivity.IsBusy(letter)),
            CpuPercent = cpu.Percent,
            PowerOk = () => PowerProbe.PowerOk(MinBatteryPercent),
            DriveOptimizing = () => DriveOptimization.Current?.Blocking == true,
            Tier = log is null ? null : new TierEngine(new TierFs(new IoPriorityHint(err => log.Warn($"ssd tier: low I/O priority hint not applied (Win32 error {err})"))), log, Path.Combine(Path.GetDirectoryName(journalDir) ?? journalDir, "tier")),
        };
    }

    private static VolumeBitmap? ReadBitmap(string letter)
    {
        try
        {
            using NtfsVolume v = NtfsVolume.Open(letter);
            return v.Bitmap();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotAdminException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static PlanFile MakePlanAtLcn(IReadOnlyList<IReadOnlyList<TraceEvent>> sessions, string origin, long zoneMib, long? start, long usedClusters, long capacityMib = 0, long maxFileBytes = long.MaxValue)
    {
        int cb = FileLayout.ClusterBytes(origin) is > 0 and int c ? c : throw new PlanRejectedException("cluster size unknown");
        return PlanFile.Make(sessions, origin, zoneMib << 20, cb, FileLayout.RelocationExtents, zoneStartLcn: start, fixedClusters: usedClusters,
            sparseFn: p => FileGuards.IsSparse(p), capacityBytes: capacityMib << 20, unmovableFn: FileGuards.RelocationUnmovable, maxFileBytes: maxFileBytes);
    }

    /// 탐지를 못 한 결과 (I/O 실패 또는 열거 불완전): 없음이 아니라 모름. 티어는 거절하고 캐시하지 않으며, 등록에는 저장하지 않습니다.
    public const string AntiCheatUnknown = LauncherScan.AntiCheatUnknown;

    private const int MaxAntiCheatFailurePaths = 3;
    private readonly record struct AntiCheatScanFailure(string Path, string ExceptionType);

    /// 등록에 저장해도 되는 탐지 결과 (모름은 null).
    public static string? KnownAntiCheat(string? found) => found == AntiCheatUnknown ? null : found;

    // 발견 때와 같은 이름 열거 (LauncherScan 과 같은 깊이, 읽기 전용). 접근 못 한 하위 폴더가 있어 못 찾았으면 모름.
    public static string? DetectAntiCheat(string dir, Func<string, int, (List<string> Names, bool Complete)>? lister = null, ILog? log = null,
        Func<string, string, bool>? shouldLog = null)
    {
        List<AntiCheatScanFailure> failures = [];
        try
        {
            string? found = LauncherScan.DetectAntiCheat(dir, lister, (path, e) => AddAntiCheatFailure(failures, path, e));
            if (found == AntiCheatUnknown)
            {
                LogAntiCheatIncomplete(log, dir, dir, failures, shouldLog);
            }

            return found;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AddAntiCheatFailure(failures, dir, e);
            LogAntiCheatIncomplete(log, dir, dir, failures, shouldLog);
            return AntiCheatUnknown;
        }
    }

    /// 자동 추적·상주 허용용 안티치트 판정. 허용 종류와 금지 종류가 함께 있으면 금지 종류를, 불완전한 탐지는 unknown 을 돌려줍니다.
    public static string? DetectAutoTraceAntiCheat(string dir, Func<string, int, (List<string> Names, bool Complete)>? lister = null, ILog? log = null,
        Func<string, string, bool>? shouldLog = null)
    {
        List<AntiCheatScanFailure> failures = [];
        try
        {
            string? found = LauncherScan.DetectAutoTraceAntiCheat(dir, lister, (path, e) => AddAntiCheatFailure(failures, path, e));
            if (found == AntiCheatUnknown)
            {
                LogAntiCheatIncomplete(log, dir, dir, failures, shouldLog);
            }

            return found;
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            LogAntiCheatFailure(log, dir, dir, e, shouldLog);
            return AntiCheatUnknown;
        }
    }

    /// 게임 하나의 자동 추적·상주 판정: 폴더의 모든 흔적 (하위 폴더 속성을 못 읽거나 열거가 끝까지 못 가면 모름) 과, 등록값과 무관하게 적용하는 Riot 식별 규칙 (Riot 게임이고 Vanguard 가 있으면 vanguard).
    public static AutoTraceVerdict DetectAutoTraceVerdict(GameSettings g, Func<bool>? vanguardInstalled = null,
        Func<string, int, (List<string> Names, bool Complete)>? lister = null, ILog? log = null, Func<string, string, bool>? shouldLog = null)
    {
        string? blocked;
        bool eacOrBattlEye;
        List<AntiCheatScanFailure> failures = [];
        try
        {
            (IReadOnlyList<string> kinds, bool complete) = LauncherScan.DetectAutoTraceKinds(g.OriginRoot, lister,
                (path, e) => AddAntiCheatFailure(failures, path, e));
            blocked = kinds.FirstOrDefault(LauncherScan.IsScopedReadBlocked) ?? (complete ? null : AntiCheatUnknown);
            eacOrBattlEye = kinds.Any(k => k is "eac" or "battleye");
            if (!complete)
            {
                LogAntiCheatIncomplete(log, g.Name, g.OriginRoot, failures, shouldLog);
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            LogAntiCheatFailure(log, g.Name, g.OriginRoot, e, shouldLog);
            return new AutoTraceVerdict(AntiCheatUnknown, false);
        }

        try
        {
            if (AntiCheat.RiotVanguard(g.OriginRoot, g.ExeNames, (vanguardInstalled ?? LauncherScan.IsVanguardInstalled)()) is { } riot)
            {
                blocked = riot;
            }
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            log?.Warn($"Vanguard check failed ({e.GetType().Name}), treated as unknown");
            blocked ??= AntiCheatUnknown;
        }

        return new AutoTraceVerdict(blocked, eacOrBattlEye);
    }

    private static void AddAntiCheatFailure(List<AntiCheatScanFailure> failures, string path, Exception error)
    {
        if (failures.Count < MaxAntiCheatFailurePaths && !failures.Any(failure => string.Equals(failure.Path, path, StringComparison.OrdinalIgnoreCase)))
        {
            failures.Add(new AntiCheatScanFailure(path, error.GetType().Name));
        }
    }

    private static void LogAntiCheatIncomplete(ILog? log, string game, string dir, IReadOnlyList<AntiCheatScanFailure> failures,
        Func<string, string, bool>? shouldLog)
    {
        if (log is null || shouldLog?.Invoke(game, AntiCheatUnknown) == false)
        {
            return;
        }

        string detail = failures.Count == 0
            ? string.Empty
            : "; failures: " + string.Join(", ", failures.Select(failure => $"{failure.Path} ({failure.ExceptionType})"));
        log.Info($"anti-cheat check incomplete (inaccessible folders under {dir}{detail}), treated as unknown");
    }

    private static void LogAntiCheatFailure(ILog? log, string game, string dir, Exception error, Func<string, string, bool>? shouldLog)
    {
        if (log is not null && shouldLog?.Invoke(game, AntiCheatUnknown) != false)
        {
            log.Warn($"anti-cheat check failed under {dir} ({error.GetType().Name}), treated as unknown");
        }
    }

    /// 읽기 기록을 디스크에 흘려 쓸 임시 파일 경로. 게임이 있는 디스크와 같은 디스크에는 쓰지 않으므로 (null) 그 경우 버퍼가 찰 때까지만 기록합니다.
    /// 앞 서비스가 비정상 종료해 남긴 6 시간 넘은 임시 파일 (임시 원본과 저장 단계의 임시 파일) 은 여기서 지웁니다.
    internal static string? SpillPath(string journalDir, IReadOnlyCollection<string>? roots, string kind)
    {
        if (roots is not { Count: > 0 })
        {
            return null;
        }

        string directory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(journalDir)) ?? string.Empty, "play_series");
        try
        {
            if (roots.Any(root => VolumeDisks.SameDisk(root, directory)))
            {
                return null;
            }

            _ = Directory.CreateDirectory(directory);
            foreach (string stale in Directory.EnumerateFiles(directory, ".*.tmp")) // 임시 원본 (.spool-*) 과 저장 단계의 임시 파일 (.<플레이 ID>.reads.tmp 등) 모두
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(stale) > TimeSpan.FromHours(6))
                {
                    File.Delete(stale);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return Path.Combine(directory, $".spool-{Guid.NewGuid():N}.{kind}.tmp");
    }

    private sealed class LiveAutoTrace(LiveSession session, ILog? log, bool diskReadLogOnly) : IAutoTrace
    {
        public FileEventSnapshot? FileEvents => session.FileEvents;

        public IReadOnlyDictionary<long, long> LostSeconds => session.LostSeconds;

        public long EventsLost => session.EventsLost;

        public IoRequestSnapshot? IoRequests => session.IoRequests;

        public PerReadDiskReadSnapshot? PerReadDiskReads => session.PerReadDiskReads;

        public void FreezeRawRecords() => session.FreezeRawRecords();

        public void NoteTriggerStart() => session.NoteTriggerStart();

        public IReadOnlyList<TraceRecord> Stop()
        {
            List<TraceRecord> records = session.Stop();
            (int names, int recorded) = session.Footprint;
            log?.Info(diskReadLogOnly
                ? $"disk read log session stopped: {session.EventsLost} events lost"
                : $"trace session stopped: {session.EventsLost} events lost, {session.Unresolved} reads dropped (name unresolved), {names} file names, {recorded} records");
            return records;
        }

        public void StopObservationAt(DateTimeOffset endedAtUtc, long endedAtTick, string reason) =>
            session.StopObservationAt(endedAtUtc, endedAtTick, reason);

        public WindowStats PauseWindow() => session.PauseWindow();

        public void ResumeWindow() => session.ResumeWindow();

        public void Dispose() => session.Dispose();
    }
}

/// "game running" 으로 건너뛸 때 막고 있는 프로세스를 로그에 남깁니다. 프로세스 목록이 바뀔 때만 남기고, 스냅샷은 키마다 RecheckEvery 간격으로만 다시 수집합니다 (주기마다 반복하지 않음).
internal sealed class BlockerNotes(AutoEnv env, ILog log)
{
    public static readonly TimeSpan RecheckEvery = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, (DateTimeOffset At, string? Text)> _last = new(StringComparer.Ordinal);

    /// 판정이 거짓이 되면 지워 다음 실행 구간에 다시 남깁니다.
    public void Clear(string key) => _ = _last.TryRemove(key, out _);

    public void Note(string key, string what, IEnumerable<GameSettings> games)
    {
        DateTimeOffset now = env.Now();
        _ = _last.TryGetValue(key, out (DateTimeOffset At, string? Text) last);
        if (last.Text is not null && now - last.At < RecheckEvery)
        {
            return;
        }

        string text = string.Join(" | ", games.Select(g => env.DescribeBlockers(g) is { } d ? $"{g.Name}: {d}" : null).OfType<string>());
        _last[key] = (now, text);
        if (text.Length > 0 && text != last.Text)
        {
            log.Info($"{what} while a game on the same disk is running; blocking processes: {text}");
        }
    }
}
