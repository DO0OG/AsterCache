using System.Diagnostics;
using AsterCache.Core.Trace;
using Xunit;

namespace AsterCache.Tests.Core;

/// 긴 프레임이 걸친 게임 디스크 요청을 고리에서 찾는 시험: 걸침 판정의 경계, 직전 쓰기, 덮어쓰기, 뒤섞인 도착 순서, 늦은 요청, 시계 확인, 틱 환산.
public sealed class DiskRequestRingTests
{
    private static readonly long F = Stopwatch.Frequency;
    private static readonly long Base = Stopwatch.GetTimestamp() - (30 * F); // 모든 요청은 30 초 전 기준 (받은 순간보다 앞서므로 같은 시계로 보임)

    private static long T(double seconds) => Base + (long)(seconds * F);

    private static DiskRequestRing Open()
    {
        var ring = new DiskRequestRing();
        ring.Begin(T(-1));
        return ring;
    }

    // 요청 하나: 시작·끝을 초로 줌 (끝 = 완료 이벤트 시각, 지연 = 끝 - 시작, 틱으로 담음)
    private static void Req(DiskRequestRing ring, bool write, double start, double end, long bytes) => ring.Add(write, T(end), (long)((end - start) * F), bytes);

    [Fact]
    public void OverlapIsStrictAtBothEdgesAndCoversStartingBeforeEndingAfterAndWholeFrame()
    {
        DiskRequestRing ring = Open();
        Req(ring, false, 9.9, 10.1, 4096);  // 프레임 시작 전에 시작해 구간 안에서 끝남
        Req(ring, true, 10.1, 10.3, 8192);  // 구간 안에서 시작해 뒤에 끝남
        Req(ring, false, 9.0, 11.0, 100);   // 구간을 통째로 덮음
        Req(ring, false, 9.5, 10.0, 7);     // 프레임 시작에 맞닿아 끝남: 걸치지 않음
        Req(ring, true, 10.2, 10.5, 9);     // 프레임 끝에 맞닿아 시작: 걸치지 않음
        Req(ring, false, 11.0, 11.5, 5);    // 구간 뒤
        Req(ring, true, 8.0, 8.5, 3);       // 구간 앞

        LongFrameDisk d = ring.Resolve(T(10), T(10.2), F);

        Assert.Equal((2, 4196L, 1, 8192L), (d.Reads, d.ReadBytes, d.Writes, d.WriteBytes));
        Assert.Equal((T(9.0), T(11.0), 100L), (d.ReadLongestStart, d.ReadLongestEnd, d.ReadLongestBytes)); // 가장 오래 걸린 읽기는 통째로 덮은 것
        Assert.Equal((T(10.1), T(10.3), 8192L), (d.WriteLongestStart, d.WriteLongestEnd, d.WriteLongestBytes));
        Assert.False(d.Partial);
    }

    [Fact]
    public void WritesEndingInTheSecondBeforeTheFrameAreCountedWithTheLongestOne()
    {
        DiskRequestRing ring = Open();
        Req(ring, true, 9.0, 9.2, 1);    // 직전 1초 안에 끝남 (0.2 초)
        Req(ring, true, 9.3, 9.9, 1);    // 직전 1초 안에 끝남 (0.6 초)
        Req(ring, true, 8.0, 8.9, 1);    // 1초 넘게 전에 끝남
        Req(ring, false, 9.5, 9.9, 1);   // 읽기는 세지 않음
        Req(ring, true, 9.9, 10.0, 1);   // 프레임 시작 시각에 끝난 것은 직전이 아님

        LongFrameDisk d = ring.Resolve(T(10), T(10.1), F);

        Assert.Equal(2, d.PriorWrites);
        Assert.InRange(d.PriorWriteLongestTicks, (long)(0.59 * F), (long)(0.61 * F));
        Assert.Equal(0, d.Writes); // 직전 쓰기는 프레임에 걸치지 않음
    }

    [Fact]
    public void RequestsAreIgnoredUntilObservationBeginsAndCoverageFollowsOpenAndClose()
    {
        var ring = new DiskRequestRing();
        ring.Add(false, T(5), 1000, 10);
        Assert.Equal(0, ring.Total);
        Assert.False(ring.Covers(T(5), T(6)));

        ring.Begin(T(1));
        ring.Close(T(20));
        ring.Close(T(25)); // 먼저 닫은 시각이 남음
        Assert.False(ring.Covers(T(0.5), T(2)));
        Assert.True(ring.Covers(T(1), T(20)));
        Assert.False(ring.Covers(T(19), T(20.5)));
        Assert.True(ring.ClosedBefore(T(21)));
        Assert.False(ring.ClosedBefore(T(19)));
    }

    [Fact]
    public void OverwrittenRequestsMarkOnlyFramesTheyCouldHaveOverlapped()
    {
        DiskRequestRing ring = Open();
        for (int i = 0; i < DiskRequestRing.Capacity + 10; i++)
        {
            ring.Add(i % 2 == 0, T(i * 0.0001), F / 10000, 1); // 6.5 초어치, 덮인 것은 앞쪽 10건 (끝 시각 0.0009 초 이하)
        }

        double span = (DiskRequestRing.Capacity + 9) * 0.0001;
        Assert.False(ring.Resolve(T(span - 0.1), T(span), F).Partial); // 덮인 요청은 이 프레임 직전 1초보다 훨씬 앞
        Assert.True(ring.Resolve(T(0.2), T(0.3), F).Partial);          // 덮인 요청 (끝 0.0009 초) 이 이 프레임 직전 1초 안에 있음
        Assert.False(ring.Resolve(T(1.5), T(1.6), F).Partial);         // 덮인 요청이 직전 1초 (0.5 초 이후) 보다 앞서 이 프레임과 무관
        Assert.Equal(DiskRequestRing.Capacity + 10L, ring.Total);
    }

    [Fact]
    public void AStaleEventArrivingLateDoesNotHideEarlierArrivingRequests()
    {
        DiskRequestRing ring = Open();
        Req(ring, false, 10.0, 10.1, 4096); // 먼저 도착한 관련 요청
        Req(ring, false, 1.0, 2.0, 1);      // 뒤늦게 도착한 아주 오래된 완료 이벤트 (도착 순서가 시각 순서와 다름)
        Req(ring, true, 10.1, 10.2, 8192);  // 그 뒤에 도착한 관련 요청

        LongFrameDisk d = ring.Resolve(T(10.0), T(10.3), F);

        Assert.Equal((1, 4096L, 1, 8192L), (d.Reads, d.ReadBytes, d.Writes, d.WriteBytes)); // 오래된 이벤트에서 검색이 끊기지 않음
    }

    [Fact]
    public void RequestsArrivingAfterAFrameWasResolvedAreCountedAsLate()
    {
        DiskRequestRing ring = Open();
        _ = ring.Resolve(T(10), T(10.2), F);

        ring.Add(false, T(10.1), 1000, 1); // 확정한 프레임의 끝보다 앞선 시각이 뒤늦게 옴
        ring.Add(false, T(10.5), 1000, 1);

        Assert.Equal(1, ring.LateRequests);
    }

    [Fact]
    public void TheWatermarkFollowsTheLatestGameDiskEventIncludingOnesNotCounted()
    {
        DiskRequestRing ring = Open();
        Assert.Equal(long.MinValue, ring.Watermark);

        Req(ring, false, 1, 2, 1);
        ring.Touch(T(7)); // 게임이 아닌 프로세스의 이벤트도 전달 중이라는 표시
        ring.Touch(T(5));

        Assert.Equal(T(7), ring.Watermark);
        Assert.Equal(1, ring.Total); // Touch 는 요청으로 세지 않음
    }

    [Fact]
    public void ClockLooksTheSameWhenEventTimesTrailTheReceiveMomentAndNotWhenTheyAreInTheFuture()
    {
        DiskRequestRing ok = Open();
        Req(ok, false, 1, 2, 1);
        Assert.Equal(0, ok.ClockErrorMs);

        DiskRequestRing future = Open();
        future.Add(false, Stopwatch.GetTimestamp() + (5 * F), 1000, 1); // 받은 순간보다 5 초 뒤의 시각
        Assert.InRange(future.ClockErrorMs, 4900, 5100);
    }

    [Theory]
    [InlineData(100.0, 3_125_000L, 312_500L)]    // 3.125 MHz 에서 100 ms 는 312,500 틱 (마이크로초로 반올림한 뒤 정수 주파수를 곱하면 96 ms 가 됨)
    [InlineData(100.0, 10_000_000L, 1_000_000L)]
    [InlineData(0.0004, 10_000_000L, 4L)]        // 마이크로초 미만도 버리지 않음
    [InlineData(-1.0, 10_000_000L, 0L)]
    [InlineData(double.NaN, 10_000_000L, 0L)]
    public void MillisecondsBecomeTicksOfTheFullFrequency(double ms, long frequency, long expected) => Assert.Equal(expected, DiskRequestRing.TicksOf(ms, frequency));

    [Fact]
    public void TheRegistryReplacesOnOpenAndReleasesOnlyTheSameRingClosingIt()
    {
        var registry = new DiskRequestRegistry();
        DiskRequestRing first = registry.Open("Game");
        DiskRequestRing second = registry.Open("game"); // 이름은 대소문자를 가리지 않음

        Assert.Same(second, registry.TryGet("Game"));
        registry.Release("Game", first);
        Assert.Same(second, registry.TryGet("Game"));
        Assert.False(second.ClosedBefore(long.MaxValue));
        registry.Release("Game", second);
        Assert.Null(registry.TryGet("Game"));
        Assert.True(second.ClosedBefore(long.MaxValue));
    }
}
