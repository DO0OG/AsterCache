using AsterCache.Core.Prefetch;
using AsterCache.Prefetch;

namespace AsterCache.Service;

/// 스트림이 읽을 목록을 묶음 크기로 자르는 순수 함수입니다.
internal static class StageStreamPlans
{
    /// 읽기 목록을 이 크기 이하 조각으로 자릅니다: FolderWarm 은 묶음을 64 MiB 이상이 모일 때까지 op 단위로 모으므로, 조각이 이 크기면 묶음은 GateBatchBytes 보다 작습니다.
    public const long PieceBytes = FolderWarm.BatchBytes / 2;

    /// 메모리 게이트가 다음 묶음으로 보는 크기 (묶음이 나올 수 있는 최대).
    public const long GateBatchBytes = FolderWarm.BatchBytes + PieceBytes;

    public static List<ReadOp> Split(IReadOnlyList<ReadOp> ops)
    {
        var pieces = new List<ReadOp>(ops.Count);
        foreach (ReadOp op in ops)
        {
            long done = 0;
            while (op.Length - done > PieceBytes)
            {
                pieces.Add(new ReadOp(op.Path, op.Offset + done, PieceBytes));
                done += PieceBytes;
            }

            pieces.Add(done == 0 ? op : new ReadOp(op.Path, op.Offset + done, op.Length - done));
        }

        return pieces;
    }
}
