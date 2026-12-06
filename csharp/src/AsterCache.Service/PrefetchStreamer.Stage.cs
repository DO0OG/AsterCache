using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Prefetch;
using AsterCache.Windows;

namespace AsterCache.Service;

/// 구간별 범위 목록 경로가 읽을 목록을 만들고 그 목록을 시작 스트림과 같은 묶음 경로로 흘립니다.
public sealed partial class PrefetchStreamer
{
    public IReadOnlyList<ReadOp>? PlanLoadPhase(GameSettings game, LoadPhaseSetFile set, LoadPhaseKeySet key, CancellationToken stop) => LoadPhasePlans.Ops(game, set, key, FileLayout.Get, stop);

    public (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue) =>
        StreamOpsCoordinated(game, ops, stop, progress, canIssue, noteIssue, null);

    public (StreamStats Stats, bool Complete) StreamOpsCoordinated(GameSettings game, IReadOnlyList<ReadOp> ops, CancellationToken stop, Action<long, long>? progress, Func<bool> canIssue, Action<string, long, bool>? noteIssue, Func<long, bool>? admit)
    {
        noteIssue?.Invoke("stream schedule", 0, false);
        return Batches([.. ops], stop, progress, canIssue, noteIssue, admit: admit); // 지금 스트림과 같은 버퍼드 묶음 경로 (스파스 파일에 섹션을 만들지 않음)
    }
}
