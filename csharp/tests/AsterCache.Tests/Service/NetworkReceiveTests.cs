using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 초 단위 네트워크 수신·송신량 (이벤트 해석과 집계) 과 프레임 간격 기록 파일. ETW 세션을 열지 않고 가짜 입력으로 확인합니다.
public sealed class NetworkReceiveTests
{
    private const long Freq = 10_000_000;

    private static byte[] Payload(uint pid, uint size)
    {
        byte[] bytes = new byte[24];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 4), pid);
        BitConverter.TryWriteBytes(bytes.AsSpan(4, 4), size);
        return bytes;
    }

    [Theory]
    [InlineData(11, true)]
    [InlineData(27, true)]
    [InlineData(43, true)]
    [InlineData(59, true)]
    [InlineData(10, false)]
    [InlineData(26, false)]
    [InlineData(42, false)]
    [InlineData(58, false)]
    public void TheDataEventsOfTcpAndUdpOverIpv4AndIpv6AreDecodedAsReceiveOrSend(int eventId, bool receive)
    {
        Assert.True(NetworkEventDecoder.TryDecode(eventId, Payload(321, 1460), out bool isReceive, out int pid, out uint size));

        Assert.Equal((receive, 321, 1460u), (isReceive, pid, size));
    }

    [Theory]
    [InlineData(12)] // 연결 시도
    [InlineData(14)] // 재전송
    [InlineData(18)] // 사용자 대신 복사
    [InlineData(49)] // UDP 연결 실패
    [InlineData(1)]
    public void ConnectionAndCopyEventsAreNotCountedAsTraffic(int eventId) =>
        Assert.False(NetworkEventDecoder.TryDecode(eventId, Payload(1, 100), out _, out _, out _));

    [Fact]
    public void APayloadShorterThanThePidAndSizeIsRejected() =>
        Assert.False(NetworkEventDecoder.TryDecode(11, new byte[7], out _, out _, out _));

    [Fact]
    public void BucketsSumBytesAndEventsPerSecondOnlyForGameProcesses()
    {
        var buckets = new NetworkBuckets(0, Freq);
        buckets.AddProcess(7);
        Assert.True(buckets.Add(7, 0, receive: true, 1000));
        Assert.True(buckets.Add(7, Freq / 2, receive: true, 500));
        Assert.True(buckets.Add(7, Freq / 2, receive: false, 80));
        Assert.True(buckets.Add(7, Freq + 1, receive: false, 40));
        Assert.False(buckets.Add(8, 0, receive: true, 9999)); // 게임 프로세스가 아님

        NetworkSecond[] seconds = [.. buckets.Take(5)];

        Assert.Equal([new NetworkSecond(0, 1500, 80, 2, 1), new NetworkSecond(1, 0, 40, 0, 1)], seconds);
        Assert.Equal(4, buckets.Accepted);
        Assert.Empty(buckets.Take(5)); // 한 번 가져간 초는 다시 나오지 않음
    }

    [Fact]
    public void AChildProcessOfAGameProcessIsCountedAndAStoppedProcessIsNot()
    {
        var buckets = new NetworkBuckets(0, Freq);
        buckets.AddProcess(7);
        buckets.StartProcess(8, parentPid: 7); // 게임이 띄운 자식
        buckets.StartProcess(9, parentPid: 1); // 게임과 무관한 프로세스

        Assert.True(buckets.Add(8, 0, true, 100));
        Assert.False(buckets.Add(9, 0, true, 100));
        buckets.StopProcess(8);
        Assert.False(buckets.Add(8, 0, true, 100)); // 번호가 재사용돼도 종료 뒤에는 세지 않음
        buckets.StartProcess(8, parentPid: 1); // 다른 프로그램이 같은 번호를 새로 씀
        Assert.False(buckets.Add(8, 0, true, 100));
    }

    [Fact]
    public void ProcessEventsOfTheKernelProcessProviderAreDecodedByVersion()
    {
        byte[] v0 = new byte[24];
        BitConverter.TryWriteBytes(v0.AsSpan(0, 4), 50u);
        BitConverter.TryWriteBytes(v0.AsSpan(12, 4), 7u);
        byte[] v3 = new byte[32];
        BitConverter.TryWriteBytes(v3.AsSpan(0, 4), 51u);
        BitConverter.TryWriteBytes(v3.AsSpan(20, 4), 8u);

        Assert.True(NetworkEventDecoder.TryDecodeProcess(1, 0, v0, out int pid0, out int parent0));
        Assert.True(NetworkEventDecoder.TryDecodeProcess(1, 4, v3, out int pid3, out int parent3));
        Assert.True(NetworkEventDecoder.TryDecodeProcess(2, 2, v3, out int stopped, out int stopParent));
        Assert.False(NetworkEventDecoder.TryDecodeProcess(3, 0, v0, out _, out _));

        Assert.Equal((50, 7, 51, 8, 51, -1), (pid0, parent0, pid3, parent3, stopped, stopParent));
    }

    [Fact]
    public void AnEndedProcessNumberIsNotCountedUntilItIsAddedAgainAndLateEventsAreCounted()
    {
        var buckets = new NetworkBuckets(0, Freq);
        buckets.AddProcess(7);
        buckets.EndProcess(7);
        Assert.False(buckets.Add(7, 0, true, 10));
        buckets.AddProcess(7);
        _ = buckets.Take(3);

        Assert.True(buckets.Add(7, 2 * Freq, true, 10)); // 이미 가져간 초에 늦게 도착: 버리고 셈
        Assert.Equal(1, buckets.Late);
        Assert.Empty(buckets.Take(10));
    }

    [Fact]
    public void FrameBucketsKeepEveryConfirmedIntervalOnlyWhenIntervalRecordingIsOn()
    {
        var on = new FrameBuckets(0, Freq, recordIntervals: true);
        var off = new FrameBuckets(0, Freq);
        foreach (FrameBuckets buckets in new[] { on, off })
        {
            buckets.AddProcess(7);
            foreach (long ms in new long[] { 100, 116, 133, 1500 })
            {
                Assert.True(buckets.Add(7, ms * Freq / 1000));
            }
        }

        FrameSecond second0 = Assert.Single(on.Take(0));
        FrameSecond plain = Assert.Single(off.Take(0));

        Assert.Equal([16 * Freq / 1000, 17 * Freq / 1000], second0.Intervals!.Select(i => i.DeltaTicks)); // 세 번째 프레임까지 (1.5 초 프레임은 다음 초)
        Assert.Null(plain.Intervals);
    }

    [Fact]
    public void FrameIntervalsRoundTripThroughTheBinaryFileAndKeepPausesAndTheCapMark()
    {
        using var dir = new TempDir();
        string path = dir.Combine("play.frames.bin");
        string session = Guid.NewGuid().ToString("N");
        DateTimeOffset started = new(2026, 12, 7, 9, 0, 0, TimeSpan.Zero);
        long origin = 1_000;

        using (var writer = new FrameIntervalFileWriter(path, session, started, origin))
        {
            writer.Add(origin + System.Diagnostics.Stopwatch.Frequency, System.Diagnostics.Stopwatch.Frequency / 60);
            writer.Add(origin + (System.Diagnostics.Stopwatch.Frequency * 3), System.Diagnostics.Stopwatch.Frequency * 2); // 멈춤도 그대로
        }

        FrameIntervalLog log = FrameIntervalFile.Read(path);

        Assert.Equal((session, started, false), (log.SessionId, log.PlayStartedAtUtc, log.Capped));
        Assert.Equal([new FrameIntervalRow(1_000_000, 16_666), new FrameIntervalRow(3_000_000, 2_000_000)], log.Rows);
    }

    [Fact]
    public void AFrameIntervalFileWhoseCountWasNeverFilledIsStillReadableByItsLength()
    {
        using var dir = new TempDir();
        string path = dir.Combine("crashed.frames.bin");
        using (var writer = new FrameIntervalFileWriter(path, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, 0))
        {
            writer.Add(System.Diagnostics.Stopwatch.Frequency, 1);
            writer.Add(System.Diagnostics.Stopwatch.Frequency * 2, 1);
        }

        byte[] bytes = File.ReadAllBytes(path);
        Array.Clear(bytes, FrameIntervalFileWriter.HeaderSize - sizeof(ulong), sizeof(ulong)); // 비정상 종료: 머리의 간격 수가 0
        File.WriteAllBytes(path, bytes);

        Assert.Equal(2, FrameIntervalFile.Read(path).Rows.Count);
    }

    private static PlaySeriesPoint Point() => new(null, null, null, null, null, null, null, null, null, null, null, null, 0, string.Empty);

    private static string Cell(string line, string column) => line.Split(',')[Array.IndexOf(PlaySeriesFormat.Header.Split(','), column)];

    [Fact]
    public void ANetworkSecondWithoutEventsIsWrittenAsZerosWhenMeasuredAndBlankWhenNot()
    {
        string measured = PlaySeriesFormat.Line(4, default, Point(), true, new PlaySeriesExtras(true, null, 0, 3));
        string valued = PlaySeriesFormat.Line(4, default, Point(), true, new PlaySeriesExtras(true, new NetworkSecond(4, 9000, 800, 7, 5), 2, 0));
        string notMeasured = PlaySeriesFormat.Line(4, default, Point(), true, new PlaySeriesExtras(false, null, 0, 0));
        string[] names = PlaySeriesFormat.Header.Split(',');

        Assert.Equal(["net_recv_bytes", "net_send_bytes", "net_recv_packets_n", "net_send_packets_n", "frame_events_lost_n", "net_events_lost_n"], names[^12..^6]);
        Assert.All(new[] { measured, valued, notMeasured }, line => Assert.Equal(names.Length, line.Split(',').Length));
        Assert.Equal(("0", "0", "0", "0", "3"), (Cell(measured, "net_recv_bytes"), Cell(measured, "net_send_bytes"), Cell(measured, "net_recv_packets_n"), Cell(measured, "net_send_packets_n"), Cell(measured, "net_events_lost_n")));
        Assert.Equal(("9000", "800", "7", "5", "2"), (Cell(valued, "net_recv_bytes"), Cell(valued, "net_send_bytes"), Cell(valued, "net_recv_packets_n"), Cell(valued, "net_send_packets_n"), Cell(valued, "frame_events_lost_n")));
        Assert.Equal((string.Empty, string.Empty), (Cell(notMeasured, "net_recv_bytes"), Cell(notMeasured, "net_events_lost_n")));
    }
}
