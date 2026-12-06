using System.Diagnostics;
using AsterCache.Core.Prefetch;

namespace AsterCache.Windows;

/// 표본 몇 곳의 읽기 결과: 읽은 표본 수, 느린 (ColdThresholdMs 초과) 표본 수, 평균 시간 (ms, 로그용).
/// 캐시에서 밀려났는가: 느린 표본이 ColdSlowSamples 곳 이상 (표본이 그보다 적으면 전부).
public sealed record ProbeResult(int Samples, int Slow, double AverageMs)
{
    public bool Cold => Samples > 0 && Slow >= Math.Min(CacheProbe.ColdSlowSamples, Samples);
}

/// 핫 범위 목록이 파일 캐시에 있는지 몇 군데를 읽어 재 봅니다 (일반 버퍼드 읽기, 읽기 전용).
public static class CacheProbe
{
    public const int SampleBytes = 1 << 20;

    /// 한 표본이 이 값을 넘으면 느린 것으로 봅니다: 파일 캐시 적중은 1 MiB 에 1 ms 미만 (보통 0.3 ms 안팎), HDD 는 10 ms 이상이라 그 사이로 잡음.
    /// SATA 디스크 자체 캐시 적중 (1 MiB 에 약 1.7 ms) 이 RAM 적중으로 세어지지 않도록 2 ms 보다 낮춤.
    public const double ColdThresholdMs = 0.8;

    /// 느린 표본이 이만큼 (표본 8 곳 중) 이상이면 캐시에 없는 것으로 봅니다: 한두 곳의 일시적 지연으로 다시 예열하지 않게.
    public const int ColdSlowSamples = 2;

    /// 느린 표본으로 세려면 읽는 동안 시스템의 페이지 읽기 누계도 읽은 쪽 수의 1/4 (하한 16 쪽, 표본이 더 작으면 그 쪽 수) 이상 늘어야 합니다:
    /// 1 MiB 가 디스크에서 읽히면 256 쪽이 늘고, 다른 프로세스의 평소 읽기는 초당 수백 쪽이라 0.8 ms 안팎에는 수십 쪽을 넘기 어려움 (드문 몰림과 겹치는 오판은 남음). 다른 작업이 CPU 를 쓸 때 읽는 스레드가 밀려 캐시 적중이 느려 보이는 것을 거름.
    public const int MinGrownPages = 16;

    /// 접근 순서 앞쪽 (게임 시작에 먼저 필요한 부분) 에서 고정으로 고르는 표본 수와, 나머지에서 고르게 고르는 표본 수.
    public const int HeadSamples = 4;
    public const int SpreadSamples = 4;

    /// 순서 목록에서 앞쪽 head 곳 (고정) + 나머지에서 고르게 spread 곳 (목록이 더 짧으면 전부) 의 시작 위치와 읽을 길이 (그 op 길이, 최대 SampleBytes: 짧은 op 는 이웃 데이터를 읽지 않게).
    /// round 가 0 보다 크면 (같은 목록을 반복해서 재는 점검) 위치를 결정적으로 옮깁니다: 앞쪽 표본은 앞쪽 head x4 곳 안에서, 나머지 표본은 각자의 구간 안에서. 앞 회차의 읽기가 그 위치를 파일 캐시에 남겨 다음 회차가 캐시 적중으로 나오는 것을 피함.
    public static List<(string Path, long Offset, int Bytes)> PickSamples(IReadOnlyList<ReadOp> ordered, int head = HeadSamples, int spread = SpreadSamples, int round = 0)
    {
        var picked = new List<(string, long, int)>();
        int h = Math.Min(head, ordered.Count);
        int rest = ordered.Count - h;
        int k = Math.Min(spread, rest);
        int front = Math.Min(ordered.Count, Math.Max(h, head * 4));
        int gap = k > 0 ? Math.Max(1, rest / k) : 1;
        var rng = new Random(unchecked(ordered.Count * 31 + round)); // 결정적 시드 + 회차
        int headShift = round > 0 && front > 0 ? rng.Next(front) : 0;
        int spreadShift = round > 0 ? rng.Next(gap) : 0;
        IEnumerable<int> idx = Enumerable.Range(0, h).Select(i => (i + headShift) % front).Concat(Enumerable.Range(0, k).Select(i => h + (int)((long)i * rest / k) + spreadShift));
        foreach (int i in idx)
        {
            ReadOp op = ordered[i];
            picked.Add((op.Path, op.Offset, (int)Math.Min(op.Length, SampleBytes)));
        }

        return picked;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Rounds = new(StringComparer.OrdinalIgnoreCase);

    /// key (게임 이름) 별 점검 회차 번호 (0 부터): PickSamples 의 round 로 넘겨 점검마다 다른 위치를 읽게 합니다.
    public static int NextRound(string key) => Rounds.AddOrUpdate(key, 0, (_, n) => n + 1);

    /// 읽은 바이트 수에 걸맞게 페이지 읽기가 늘었다고 볼 최소 쪽 수.
    public static long PagesNeeded(int bytes)
    {
        long pages = (bytes + 4095L) / 4096;
        return Math.Max(pages / 4, Math.Min(MinGrownPages, pages));
    }

    /// 표본마다 읽어 걸린 시간 (ms) 을 재고 slowMs 를 넘고 그동안 pageReads (시스템의 페이지 읽기 누계, 기본은 실제 조회) 도 PagesNeeded 이상 늘었으면 느린 것으로 판정합니다 (기본은 1 MiB 용 기준). 누계를 읽을 수 없으면 (null) 시간만으로 봅니다. 열 수 없거나 읽을 것이 없는 표본은 뺍니다. 모두 빠지면 null.
    /// ct 가 취소되면 표본 사이에서 멈추고 null (부분 결과로 판정하지 않음).
    [ThreadStatic]
    private static int _slowBeforeCancel;

    /// 마지막 Probe 가 취소로 null 을 돌려주기 전에 읽은 느린 (디스크에서 읽힌) 표본 수를 한 번 돌려주고 지움 (부르는 스레드 기준: 판정에는 쓰지 않고 읽은 양 집계에만 씀).
    public static int TakeSlowBeforeCancel()
    {
        int slow = _slowBeforeCancel;
        _slowBeforeCancel = 0;
        return slow;
    }

    public static ProbeResult? Probe(IReadOnlyList<(string Path, long Offset, int Bytes)> samples, double slowMs = ColdThresholdMs, CancellationToken ct = default, Func<bool>? canIssue = null, Func<uint?>? pageReads = null)
    {
        pageReads ??= SystemPageReads.Query;
        byte[] buf = new byte[SampleBytes];
        double total = 0;
        int ok = 0;
        int slow = 0;
        _slowBeforeCancel = 0;
        foreach ((string path, long offset, int bytes) in samples)
        {
            if (ct.IsCancellationRequested || (canIssue is not null && !canIssue()))
            {
                _slowBeforeCancel = slow;
                return null;
            }

            try
            {
                using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
                f.Seek(offset, SeekOrigin.Begin);
                uint? before = pageReads();
                var watch = Stopwatch.StartNew();
                int got = f.Read(buf, 0, bytes);
                watch.Stop();
                uint? after = pageReads();
                if (got > 0)
                {
                    double ms = watch.Elapsed.TotalMilliseconds;
                    total += ms;
                    ok++;
                    slow += ms > slowMs && (before is not { } b || after is not { } a || unchecked(a - b) >= PagesNeeded(got)) ? 1 : 0;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 게임이 배타적으로 연 파일 등은 표본에서 제외
            }
        }

        return ok == 0 ? null : new ProbeResult(ok, slow, total / ok);
    }
}
