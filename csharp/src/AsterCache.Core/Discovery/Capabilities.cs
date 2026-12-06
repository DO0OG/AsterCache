namespace AsterCache.Core.Discovery;

public enum CapabilityFeature
{
    BaselineRead,
    NewPrefetch,
    Trace,
    AutoTrace,
    ResidentStartTouch,
    ResidentHold,
    Pin,
    Hold,
    Relocate,
    Tier,
    LobbyHint,
    ShadowPlan,
}

public enum CapabilityOutcome
{
    Allow,
    Block,
    Unknown,
}

public sealed record CapabilityDecision(CapabilityOutcome Outcome, string Reason);

public static class Capabilities
{
    public static CapabilityDecision Decide(CapabilityFeature feature, string? antiCheatKind) => feature switch
    {
        CapabilityFeature.BaselineRead => Allow("existing read-only path"),
        CapabilityFeature.NewPrefetch => NewPrefetch(antiCheatKind),
        CapabilityFeature.Trace => Trace(antiCheatKind),
        CapabilityFeature.AutoTrace => ScopedReadPermission(antiCheatKind, "automatic disk trace"),
        CapabilityFeature.ResidentStartTouch => ScopedReadPermission(antiCheatKind, "resident start touch"),
        CapabilityFeature.ResidentHold => ScopedReadPermission(antiCheatKind, "resident hold"),
        CapabilityFeature.Pin => Pin(antiCheatKind),
        CapabilityFeature.Hold => Hold(antiCheatKind),
        CapabilityFeature.Relocate => Relocate(antiCheatKind),
        CapabilityFeature.Tier => Tier(antiCheatKind),
        CapabilityFeature.LobbyHint => Allow("existing lobby hint path"),
        CapabilityFeature.ShadowPlan => Allow("planning performs no file I/O"),
        _ => Unknown("unsupported capability"),
    };

    /// 아직 배선되지 않은 정책 기본값 (테스트에서만 확인).
    private static CapabilityDecision NewPrefetch(string? kind)
    {
        if (kind is null)
        {
            return Allow("no anti-cheat detected");
        }

        // 설계 R-03: Vanguard 기준선만 새 예열을 허용합니다. 대소문자가 다른 값과 미지 값도 막습니다.
        return kind switch
        {
            "vanguard" => Allow("Vanguard baseline; read-only prefetch"),
            _ => Block("new prefetch is allowed only for Vanguard or no anti-cheat"),
        };
    }

    private static CapabilityDecision Trace(string? kind) => ForbidsTrace(kind)
        ? Block("current trace policy forbids this anti-cheat kind")
        : Allow("current trace policy allows this anti-cheat kind");

    private static CapabilityDecision ScopedReadPermission(string? kind, string feature) => kind is null or "eac" or "battleye" or "ricochet"
        ? Allow($"{feature} is allowed for this anti-cheat kind")
        : Block($"{feature} is forbidden for this anti-cheat kind");

    private static CapabilityDecision Pin(string? kind) => ForbidsPin(kind)
        ? Block("current pin policy forbids this anti-cheat kind")
        : Allow("current pin policy allows this anti-cheat kind");

    /// 아직 배선되지 않은 정책 기본값 (테스트에서만 확인): 현재 재배치 경로는 unknown·빈 문자열도 막지 않아 (AutoRelocatorTests 가 고정) 연결하면 결과가 달라짐.
    // AutoRelocator keeps the supplemental profile replan and confirmation marker checks. 설계에 따라 unknown(대소문자 무관)과 빈 문자열만 막습니다.
    private static CapabilityDecision Relocate(string? kind) => kind == "" || string.Equals(kind, "unknown", StringComparison.OrdinalIgnoreCase)
        ? Block("unknown or empty anti-cheat blocks relocation")
        : Allow("existing relocation path; only unknown or empty detection is gated");

    /// AutoTier 가 적용·되돌림 판단에 씁니다 (안티치트가 있으면 종류와 상관없이 거절).
    private static CapabilityDecision Tier(string? kind) => kind is null
        ? Allow("no anti-cheat is present")
        : Block("tiering is refused when any anti-cheat kind is present");

    // 게임 실행 중 유지 목록 매핑 유지 (memory.keep_hold): 서비스 자기 프로세스의 읽기 전용 매핑이고 게임·런처·안티치트 프로세스를 열지 않습니다. 추적을 금지하는 종류에서는 하지 않고, 리코셰와 안티치트가 없는 게임은 허용합니다 (고정과 달리 리코셰를 막지 않음).
    private static CapabilityDecision Hold(string? kind) => ForbidsHold(kind)
        ? Block("current hold policy forbids this anti-cheat kind")
        : Allow("current hold policy allows this anti-cheat kind");

    private static bool ForbidsHold(string? kind) => ForbidsTrace(kind);

    private static bool ForbidsTrace(string? kind) => kind is "eac" or "battleye" or "vanguard" or "kernel" or "unknown";

    private static bool ForbidsPin(string? kind) => ForbidsTrace(kind) || kind == "ricochet";

    private static CapabilityDecision Allow(string reason) => new(CapabilityOutcome.Allow, reason);

    private static CapabilityDecision Block(string reason) => new(CapabilityOutcome.Block, reason);

    private static CapabilityDecision Unknown(string reason) => new(CapabilityOutcome.Unknown, reason);
}
