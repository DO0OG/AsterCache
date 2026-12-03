namespace AsterCache.Core.Trace;

/// 파일 배치 표에서 물리 디스크 구간을 파일 구간으로 바꾸는 행입니다. FileNumber 는 Files 의 0 기반 인덱스이며, -1 은 파일 오프셋을 풀 수 없는 구간입니다.
public readonly record struct IoReadLayoutRange(uint DiskNumber, long DiskOffset, long FileOffset, long Length, int FileNumber);

/// 종료 후 파일 배치 조회가 만든 읽기 매핑 표입니다. 파일 표는 IoSummary.Files 와 같은 순서입니다.
public sealed record IoReadLayout(IReadOnlyList<IoSummaryFile> Files, IReadOnlyList<IoReadLayoutRange> Ranges);
