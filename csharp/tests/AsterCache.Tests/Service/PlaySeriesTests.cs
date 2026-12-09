using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tests.Windows;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 플레이의 초 단위 기록 (열 만들기, 프로세스별 CPU 차이, 파일 쓰기·보관), 서비스 동작 표시, 표본 확인의 위치 고르기. 서비스 연결은 가짜 프레임 세션·가짜 조회로 확인합니다.
public sealed class PlaySeriesTests
{
    private const long Mib = 1L << 20;
    private static readonly DateTimeOffset Start = new(2026, 11, 21, 20, 1, 34, TimeSpan.Zero);

    // ---- 초 단위 값 (원시 값의 앞뒤 차이) ----

    private static PlaySeriesRaw Raw(long idle, long total, IReadOnlyList<ProcessUsage> processes, long? repurposed = null, uint? pageReads = null, string ops = "") =>
        new(idle, total, processes, 200, 7000, repurposed, pageReads, 6500, 3000, ops);

    private static PlayDiskCounters Disk(uint number, long readBytes, uint reads, long readTime, long writeBytes, uint writes, long writeTime, uint queue = 0) =>
        new(number, readBytes, reads, readTime, 0, queue, writeBytes, writes, writeTime);

    [Fact]
    public void CpuIsTheShareOfAllLogicalProcessorsPerGameServiceAndTheTwoBusiestOtherNamesAndSameNamesAreAdded()
    {
        var builder = new PlaySeriesBuilder();
        List<ProcessUsage> first =
        [
            new(0, "Idle", 5000, 0), new(100, "game.exe", 1000, 0), new(101, "gamehelper.exe", 0, 0), new(200, "AsterCache.Service.exe", 0, 0),
            new(300, "chrome.exe", 100, 0), new(301, "chrome.exe", 100, 0), new(400, "obs.exe", 0, 0), new(500, "tiny.exe", 0, 0),
        ];
        List<ProcessUsage> second =
        [
            new(0, "Idle", 5500, 0), new(100, "game.exe", 1400, 5000), new(101, "gamehelper.exe", 100, 0), new(200, "AsterCache.Service.exe", 10, 0),
            new(300, "chrome.exe", 400, 0), new(301, "chrome.exe", 400, 0), new(400, "obs.exe", 100, 9000), new(500, "tiny.exe", 5, 0), new(600, "new.exe", 20, 0),
        ];

        PlaySeriesPoint start = builder.Next(Raw(1000, 10_000, first), [100, 101], [], []);
        PlaySeriesPoint point = builder.Next(Raw(1500, 11_000, second, ops: "keep"), [100, 101], [], []); // 시스템 전체 1000 틱 중 유휴 500

        Assert.Null(start.CpuSystemPct); // 앞의 값이 없는 첫 초는 차이 값이 없음
        Assert.Null(start.CpuGamePct);
        Assert.Equal(50.0, point.CpuSystemPct);
        Assert.Equal(50.0, point.CpuGamePct); // 게임 프로세스 둘의 합 (400 + 100)
        Assert.Equal(1.0, point.CpuServicePct);
        Assert.Equal(("chrome.exe", 60.0), point.Other1); // 같은 이름은 합쳐서 셈 (300 + 300)
        Assert.Equal(("obs.exe", 10.0), point.Other2);
        Assert.Equal(("obs.exe", 9000L), (point.WriteName, point.WriteBytes)); // 쓰기는 모든 프로세스 중 가장 큰 이름
        Assert.Equal("keep", point.Ops);
        Assert.Equal(7000, point.AvailableMib);
        Assert.Equal((6500, 3000), (point.GpuMib, point.GpuGameMib));
    }

    [Fact]
    public void TheWholePlayAddsOtherCpuByNameWithoutTheGameTheServiceAndTheIdleProcessAndSummarizesTheTopEightWithTheRest()
    {
        var builder = new PlaySeriesBuilder();
        static long Sec(double seconds) => (long)(seconds * 10_000_000); // 100 ns 틱
        static List<ProcessUsage> Procs(int step) =>
        [
            new(0, "Idle", Sec(900) * step, 0), new(100, "game.exe", Sec(100) * step, 0), new(200, "AsterCache.Service.exe", Sec(1) * step, 0), new(300, "chrome.exe", Sec(5) * step, 0), new(301, "Chrome.exe", Sec(5) * step, 0),
            new(400, "obs.exe", Sec(3) * step, 0), .. Enumerable.Range(0, 8).Select(i => new ProcessUsage(500 + i, "p" + i + ".exe", Sec(0.1 * (i + 1)) * step, 0)),
        ];

        _ = builder.Next(Raw(0, 1000, Procs(0)), [100], [], []);
        _ = builder.Next(Raw(0, 2000, Procs(1)), [100], [], []);
        _ = builder.Next(Raw(0, 3000, Procs(2)), [100], [], []);

        IReadOnlyDictionary<string, long> total = builder.PlayCpuByName;
        Assert.Equal(Sec(20), total["chrome.exe"]); // 같은 이름 (대소문자 무시) 의 두 프로세스를 합쳐 두 초에 걸쳐 더함
        Assert.Equal(Sec(6), total["obs.exe"]);
        Assert.False(total.ContainsKey("game.exe"));
        Assert.False(total.ContainsKey("AsterCache.Service.exe"));
        Assert.False(total.ContainsKey("Idle"));
        Assert.Equal("CPU outside the game and the service over this play (core-seconds): chrome.exe 20.0, obs.exe 6.0, p7.exe 1.6, p6.exe 1.4, p5.exe 1.2, p4.exe 1.0, p3.exe 0.8, p2.exe 0.6, 2 other names 0.6", PlaySeriesFormat.OtherCpuSummary(total));
        Assert.Null(PlaySeriesFormat.OtherCpuSummary(new Dictionary<string, long>()));
        Assert.Equal("CPU outside the game and the service over this play (core-seconds): a 1.0", PlaySeriesFormat.OtherCpuSummary(new Dictionary<string, long> { ["a"] = Sec(1) })); // 나머지가 없으면 그 항목 없음
    }

    [Fact]
    public void ThePlayTotalKeepsAtMostTheNameLimitAndAddsTheCpuOfLaterNewNamesToTheRestOnly()
    {
        var builder = new PlaySeriesBuilder();
        static List<ProcessUsage> Procs(long cpu, int names) => [.. Enumerable.Range(0, names).Select(i => new ProcessUsage(1000 + i, "n" + i + ".exe", cpu, 0))];

        _ = builder.Next(Raw(0, 1000, Procs(0, 300)), [], [], []);
        _ = builder.Next(Raw(0, 2000, Procs(10_000_000, 300)), [], [], []); // 이름 300개가 한 초에 코어-초 1.0 씩
        _ = builder.Next(Raw(0, 3000, Procs(20_000_000, 300)), [], [], []); // 이미 담긴 이름은 계속 더함

        Assert.Equal(PlaySeriesBuilder.PlayCpuNameLimit, builder.PlayCpuByName.Count);
        Assert.All(builder.PlayCpuByName.Values, v => Assert.Equal(20_000_000L, v));
        Assert.Equal((300 - PlaySeriesBuilder.PlayCpuNameLimit) * 20_000_000L, builder.PlayCpuOverflow);
        string? line = PlaySeriesFormat.OtherCpuSummary(builder.PlayCpuByName, builder.PlayCpuOverflow);
        Assert.EndsWith($", {PlaySeriesBuilder.PlayCpuNameLimit - 8}+ other names {((PlaySeriesBuilder.PlayCpuNameLimit - 8) * 2.0) + ((300 - PlaySeriesBuilder.PlayCpuNameLimit) * 2.0):F1}", line, StringComparison.Ordinal);
    }

    private static ProcessUsage W(int pid, string name, long write, long created = 1) => new(pid, name, 0, write, 0, 0, created);

    [Fact]
    public void ProcessWritesAreSplitIntoGameServiceSystemAndTheOthersWithTheBiggestOtherNamed()
    {
        var builder = new PlaySeriesBuilder();
        PlaySeriesPoint start = builder.Next(Raw(0, 1000, [W(0, "Idle", 0), W(4, "System", 1000), W(100, "game.exe", 100), W(101, "helper.exe", 0), W(200, "AsterCache.Service.exe", 50), W(300, "chrome.exe", 10), W(400, "obs.exe", 0)]), [100, 101], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, [W(0, "Idle", 0), W(4, "System", 6000), W(100, "game.exe", 400), W(101, "helper.exe", 30), W(200, "AsterCache.Service.exe", 80), W(300, "chrome.exe", 510), W(400, "obs.exe", 4096), W(500, "new.exe", 9999, 7)]), [100, 101], [], []);

        Assert.Null(start.Writers); // 앞의 값이 없는 첫 초
        Assert.Equal(new PlaySeriesWriters(330, 30, 5000, 4596, "obs.exe", 4096), point.Writers); // 게임 둘의 합, 서비스, System, 그 밖은 chrome 500 + obs 4096 (이 초에 뜬 new.exe 는 셈하지 않음)
        string line = PlaySeriesFormat.Line(9, default, point);
        Assert.Equal(("330", "30", "5000", "obs.exe", "4096", "4596"), (Cell(line, "proc_write_game_bytes"), Cell(line, "proc_write_service_bytes"), Cell(line, "proc_write_system_bytes"), Cell(line, "proc_write_other_top_name"), Cell(line, "proc_write_other_top_bytes"), Cell(line, "proc_write_other_bytes")));
        Assert.Equal("proc_write_other_bytes", PlaySeriesFormat.Header.Split(',')[^13]); // 그 뒤에 네트워크·유실 열 여섯 개와 게임 밖 프로세스 값 여섯 개가 더해짐
    }

    [Fact]
    public void ProcessWritesSkipAProcessThatDisappearedOrWhoseNumberWasReusedOrWhoseTotalWentBackAndLeaveUnreadCellsEmpty()
    {
        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, [W(100, "game.exe", 9000), W(200, "AsterCache.Service.exe", 500), W(300, "gone.exe", 100), W(301, "reused.exe", 1_000_000), W(302, "shrunk.exe", 5000)]), [100], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, [W(100, "game.exe", 9100), W(200, "AsterCache.Service.exe", 600), W(301, "other.exe", 2_000_000, created: 2), W(302, "shrunk.exe", 10)]), [100], [], []); // 300 은 끝남, 301 은 번호를 다른 프로세스가 씀 (새 누계가 앞 값보다 큼), 302 는 누계가 줄음

        Assert.Equal(new PlaySeriesWriters(100, 100, null, 0, null, 0), point.Writers); // System 항목이 없으면 그 값만 null, 그 밖은 0 (이름 없음)
        string line = PlaySeriesFormat.Line(3, default, point);
        Assert.Equal(("100", "100", string.Empty, string.Empty, string.Empty, "0"), (Cell(line, "proc_write_game_bytes"), Cell(line, "proc_write_service_bytes"), Cell(line, "proc_write_system_bytes"), Cell(line, "proc_write_other_top_name"), Cell(line, "proc_write_other_top_bytes"), Cell(line, "proc_write_other_bytes")));

        PlaySeriesPoint third = builder.Next(Raw(0, 2500, [W(100, "game.exe", 9100), W(200, "AsterCache.Service.exe", 600), W(301, "other.exe", 2_000_500, created: 2), W(302, "shrunk.exe", 10)]), [100], [], []);
        Assert.Equal(new PlaySeriesWriters(0, 0, null, 500, "other.exe", 500), third.Writers); // 번호를 다시 쓴 프로세스도 다음 표본부터는 셈 (그 밖의 프로세스로)

        PlaySeriesPoint none = builder.Next(Raw(0, 3000, []), [100], [], []); // 프로세스 목록을 못 읽은 초
        Assert.Null(none.Writers);
        string empty = PlaySeriesFormat.Line(4, default, none);
        Assert.Equal(PlaySeriesFormat.Header.Split(',').Length, empty.Split(',').Length);
        Assert.Equal(string.Empty, Cell(empty, "proc_write_game_bytes"));
    }

    [Fact]
    public void ADeadGameProcessNumberReusedByAnotherProgramIsNotCountedAsGameWritesEvenAfterTheFirstSample()
    {
        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, [W(100, "game.exe", 100, created: 1)]), [100], [], []);
        Assert.Equal(new PlaySeriesWriters(50, null, null, 0, null, 0), builder.Next(Raw(0, 2000, [W(100, "game.exe", 150, created: 1)]), [100], [], []).Writers);

        // 게임 프로세스가 끝나고 다른 프로그램이 같은 번호를 씀 (게임 번호 목록에는 그대로 남아 있음): 첫 표본은 앞 값이 다른 프로세스라 셈하지 않음
        Assert.Equal(new PlaySeriesWriters(0, null, null, 0, null, 0), builder.Next(Raw(0, 3000, [W(100, "browser.exe", 5000, created: 9)]), [100], [], []).Writers);
        // 다음 표본부터는 앞 값과 생성 시각이 같지만, 처음 보인 게임의 생성 시각과 달라 게임이 아니라 그 밖의 프로세스
        Assert.Equal(new PlaySeriesWriters(0, null, null, 400, "browser.exe", 400), builder.Next(Raw(0, 4000, [W(100, "browser.exe", 5400, created: 9)]), [100], [], []).Writers);
    }

    [Fact]
    public void ASampleLaterThanTheLimitLeavesTheSixWriterCellsEmptyAndTheNextOnTimeSampleCountsAgain()
    {
        long now = 0;
        var builder = new PlaySeriesBuilder(() => now);
        long second = Stopwatch.Frequency;
        List<ProcessUsage> Procs(long write) => [W(100, "game.exe", write), W(300, "obs.exe", 2 * write)];

        _ = builder.Next(Raw(0, 1000, Procs(0)), [100], [], []);
        now += second; // 제때 (1 초)
        Assert.Equal(new PlaySeriesWriters(10, null, null, 20, "obs.exe", 20), builder.Next(Raw(0, 2000, Procs(10)), [100], [], []).Writers);
        now += 3 * second; // 3 초 늦은 표본: 그 사이 쓰기 전량이 한 초에 실리므로 비움
        PlaySeriesPoint late = builder.Next(Raw(0, 3000, Procs(1010)), [100], [], []);
        Assert.Null(late.Writers);
        Assert.Equal(("obs.exe", 2000L), (late.WriteName, late.WriteBytes)); // 기존 열은 그대로
        string line = PlaySeriesFormat.Line(5, default, late);
        Assert.All(new[] { "proc_write_game_bytes", "proc_write_service_bytes", "proc_write_system_bytes", "proc_write_other_top_name", "proc_write_other_top_bytes", "proc_write_other_bytes" }, c => Assert.Equal(string.Empty, Cell(line, c)));
        now += second + second / 2; // 딱 한계 (1.5 초) 는 셈
        Assert.Equal(new PlaySeriesWriters(5, null, null, 10, "obs.exe", 10), builder.Next(Raw(0, 4000, Procs(1015)), [100], [], []).Writers);
    }

    [Fact]
    public void AnImageNameWithACommaOrQuoteIsWrappedAsCsvInTheTopWriterCell()
    {
        var point = new PlaySeriesPoint(null, null, null, null, null, null, null, null, null, null, null, null, 0, string.Empty, Writers: new PlaySeriesWriters(1, 2, 3, 44, "a,\"b\".exe", 44));
        string line = PlaySeriesFormat.Line(1, default, point);

        Assert.EndsWith(",1,2,3,\"a,\"\"b\"\".exe\",44,44,,,,,,,,,,,,", line); // 끝의 네트워크·유실 여섯 칸과 게임 밖 프로세스 여섯 칸은 비어 있음
        Assert.EndsWith(",1,2,3,plain.exe,44,44,,,,,,,,,,,,", PlaySeriesFormat.Line(1, default, point with { Writers = new PlaySeriesWriters(1, 2, 3, 44, "plain.exe", 44) }));
    }

    [Fact]
    public void AProcessWhoseTimeWentBackwardsCountsAsZeroAndAnEmptyProcessListLeavesOnlyTheSystemValues()
    {
        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, [new(100, "game.exe", 900, 50), new(300, "a.exe", 800, 0)]), [100], [], []);
        PlaySeriesPoint point = builder.Next(Raw(100, 2000, [new(100, "game.exe", 100, 10), new(300, "a.exe", 900, 0)]), [100], [], []); // 번호가 다시 쓰여 값이 줄어듦

        Assert.Equal(0.0, point.CpuGamePct);
        Assert.Equal(("a.exe", 10.0), point.Other1);
        Assert.Null(point.WriteName);

        PlaySeriesPoint noProcesses = builder.Next(Raw(200, 3000, []), [100], [], []);
        Assert.Equal(90.0, noProcesses.CpuSystemPct);
        Assert.Null(noProcesses.CpuGamePct);
        Assert.Null(noProcesses.Other1);
    }

    [Fact]
    public void ReusedStandbyBytesAndSystemPageReadsAreDifferencesWithThe32BitCounterWrapping()
    {
        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, [], repurposed: 5000 * Mib, pageReads: uint.MaxValue - 1), [], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, [], repurposed: 5512 * Mib, pageReads: 5), [], [], []);

        Assert.Equal(512.0, point.ReusedMib);
        Assert.Equal(7, point.PageReads);
    }

    [Fact]
    public void DiskValuesSumTheMatchingDisksSkipResetOnesAndWrapTheCounts()
    {
        IReadOnlyList<PlayDiskCounters> before = [Disk(1, 1000, uint.MaxValue - 1, 100_000, 5000, 10, 20_000), Disk(2, 500, 1, 0, 0, 0, 0), Disk(3, 100, 1, 1, 1, 1, 1)];
        IReadOnlyList<PlayDiskCounters> after = [Disk(1, 5096, 3, 140_000, 9000, 14, 60_000, queue: 2), Disk(2, 100, 2, 0, 0, 0, 0), Disk(4, 1, 1, 1, 1, 1, 1)]; // 디스크 2 는 누계가 줄어 뺌, 3 은 사라짐, 4 는 짝이 없음

        PlaySeriesDisk disk = Assert.IsType<PlaySeriesDisk>(PlaySeriesBuilder.Disk(before, after));

        Assert.Equal((5UL, 4096L, 40_000 / 10_000d / 5), (disk.ReadCount, disk.ReadBytes, disk.ReadMeanMs)); // 32비트 순환: 3 - (2^32 - 2) = 5
        Assert.Equal((4UL, 4000L, 40_000 / 10_000d / 4, 2U), (disk.WriteCount, disk.WriteBytes, disk.WriteMeanMs, disk.Queue));
        Assert.Null(PlaySeriesBuilder.Disk(before, [Disk(9, 0, 0, 0, 0, 0, 0)]));
    }

    [Fact]
    public void AfterAResetTheFirstSecondHasNoDifferenceValuesSoSeveralSecondsAreNeverWrittenAsOne()
    {
        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, [new(100, "game.exe", 0, 0)], repurposed: 0, pageReads: 0), [100], [], []);
        builder.Reset(); // 값을 못 읽은 몇 초
        PlaySeriesPoint point = builder.Next(Raw(500, 9000, [new(100, "game.exe", 4000, 9000)], repurposed: 900 * Mib, pageReads: 5000), [100], [], []);

        Assert.Equal((null, null, null, null, null), (point.CpuSystemPct, point.CpuGamePct, point.ReusedMib, point.PageReads, point.WriteName));
        Assert.Equal(7000, point.AvailableMib); // 절대값 칸은 그대로
        PlaySeriesPoint next = builder.Next(Raw(1000, 10_000, [new(100, "game.exe", 4500, 9000)], repurposed: 901 * Mib, pageReads: 5010), [100], [], []);
        Assert.Equal((50.0, 1.0, 10L), (next.CpuGamePct, next.ReusedMib, next.PageReads)); // 기준이 새로 잡힌 뒤에는 다시 차이가 나옴
    }

    // ---- 줄 만들기 ----

    private static string Cell(string line, string column) => line.Split(',')[Array.IndexOf(PlaySeriesFormat.Header.Split(','), column)];

    [Fact]
    public void EveryLineHasTheSameNumberOfCellsAsTheHeaderAndTheValuesSitInTheirColumns()
    {
        int columns = PlaySeriesFormat.Header.Split(',').Length;
        var point = new PlaySeriesPoint(86.04, 55.5, 0.26, ("chrome,exe", 12.34), null, 5738, 512.26, 1234, 6852, 3000, new PlaySeriesDisk(17, 1_048_576, 2.5, 3, 4096, 0.126, 4), "backup.exe", 987654, "keep+stream");

        string full = PlaySeriesFormat.Line(61, new FrameSecond(61, 58, 133.4, 2, 1, 1, 1500), point);
        string noDisk = PlaySeriesFormat.Line(62, default, point with { Disk = null, WriteName = null });
        string noPoint = PlaySeriesFormat.Line(63, new FrameSecond(63, 60, 16.7, 0, 0), null);

        Assert.All([full, noDisk, noPoint], line => Assert.Equal(columns, line.Split(',').Length));
        Assert.Equal(("61", "58", "133.4", "2", "1", "1", "1500.0"), (Cell(full, "t_s"), Cell(full, "frames"), Cell(full, "max_frame_ms"), Cell(full, "over50_n"), Cell(full, "over100_n"), Cell(full, "pauses_n"), Cell(full, "pause_max_ms")));
        Assert.Equal(("86.0", "55.5", "0.3", "chrome_exe", "12.3", string.Empty), (Cell(full, "cpu_sys_pct"), Cell(full, "cpu_game_pct"), Cell(full, "cpu_service_pct"), Cell(full, "cpu_other1_name"), Cell(full, "cpu_other1_pct"), Cell(full, "cpu_other2_name"))); // 이름의 쉼표는 밑줄로
        Assert.Equal(("5738", "512.3", "1234", "6852", "3000"), (Cell(full, "avail_mib"), Cell(full, "standby57_reused_mib"), Cell(full, "page_reads_n"), Cell(full, "gpu_mib"), Cell(full, "gpu_game_mib")));
        Assert.Equal(("17", "1048576", "2.50", "3", "4096", "0.13", "4"), (Cell(full, "disk_read_n"), Cell(full, "disk_read_bytes"), Cell(full, "disk_read_mean_ms"), Cell(full, "disk_write_n"), Cell(full, "disk_write_bytes"), Cell(full, "disk_write_mean_ms"), Cell(full, "disk_queue")));
        Assert.Equal(("backup.exe", "987654", "keep+stream"), (Cell(full, "write_anyvol_top_name"), Cell(full, "write_anyvol_top_bytes"), Cell(full, "service_ops")));
        Assert.Equal(string.Empty, Cell(noDisk, "disk_read_n"));
        Assert.Equal((string.Empty, string.Empty), (Cell(noDisk, "write_anyvol_top_name"), Cell(noDisk, "write_anyvol_top_bytes")));
        Assert.Equal(("63", "60", "16.7", string.Empty, string.Empty), (Cell(noPoint, "t_s"), Cell(noPoint, "frames"), Cell(noPoint, "max_frame_ms"), Cell(noPoint, "cpu_sys_pct"), Cell(noPoint, "service_ops")));
    }

    [Fact]
    public void WithoutFramesTheSixFrameCellsAreEmptyAndTheOtherCellsAndTheCellCountAreTheSame()
    {
        int columns = PlaySeriesFormat.Header.Split(',').Length;
        var point = new PlaySeriesPoint(86.04, 55.5, 0.26, ("chrome.exe", 12.34), null, 5738, 512.26, 1234, 6852, 3000, new PlaySeriesDisk(17, 1_048_576, 2.5, 3, 4096, 0.126, 4), "backup.exe", 987654, "keep");

        string with = PlaySeriesFormat.Line(7, default, point);
        string without = PlaySeriesFormat.Line(7, default, point, withFrames: false);
        string noPoint = PlaySeriesFormat.Line(8, default, null, withFrames: false);

        Assert.Equal(columns, without.Split(',').Length);
        Assert.Equal(columns, noPoint.Split(',').Length);
        Assert.Equal(("7", "0"), (Cell(with, "t_s"), Cell(with, "frames"))); // 프레임 0 개는 0, 프레임을 못 잼은 빈 칸
        Assert.All(["frames", "max_frame_ms", "over50_n", "over100_n", "pauses_n", "pause_max_ms"], c => Assert.Equal(string.Empty, Cell(without, c)));
        Assert.Equal(with.Split(',')[7..], without.Split(',')[7..]); // 프레임 칸 뒤는 그대로
        Assert.Equal("7", Cell(without, "t_s"));
    }

    [Fact]
    public void TheGameReadBytesWorkingSetAndLoadPhaseColumnsComeLastSoTheOtherColumnsStayInPlaceAndAFirstSecondLeavesTheDifferenceEmpty()
    {
        var builder = new PlaySeriesBuilder();
        List<ProcessUsage> first = [new(100, "game.exe", 0, 0, 10 * Mib, 2000 * Mib), new(101, "helper.exe", 0, 0, 1 * Mib, 100 * Mib), new(300, "chrome.exe", 0, 0, 500 * Mib, 900 * Mib)];
        List<ProcessUsage> second = [new(100, "game.exe", 0, 0, 40 * Mib, 2500 * Mib), new(101, "helper.exe", 0, 0, 1 * Mib, 150 * Mib), new(102, "new.exe", 0, 0, 900 * Mib, 50 * Mib), new(300, "chrome.exe", 0, 0, 900 * Mib, 900 * Mib)];

        PlaySeriesPoint start = builder.Next(Raw(0, 1000, first), [100, 101, 102], [], [], LoadState.Loading);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, second), [100, 101, 102], [], [], LoadState.NotLoading);

        Assert.Equal((null, null), (start.GameReadBytes, start.GameWorkingSetMib)); // 앞의 값이 없는 첫 초
        Assert.Equal((30L * Mib, 2700L), (point.GameReadBytes, point.GameWorkingSetMib)); // 게임 프로세스만: 읽기 증가분 (새로 보인 프로세스는 셈하지 않음), 작업 집합 (2500 + 150 + 50)
        string[] names = PlaySeriesFormat.Header.Split(',');
        Assert.Equal(["service_ops", "game_read_bytes", "game_ws_mib", "load_phase"], names[^39..^35]); // 그 뒤에 게임 밖 프로세스 열이 더해짐 (아래 테스트)
        string line = PlaySeriesFormat.Line(5, default, point);
        Assert.Equal(((30L * Mib).ToString(CultureInfo.InvariantCulture), "2700", "not_loading"), (Cell(line, "game_read_bytes"), Cell(line, "game_ws_mib"), Cell(line, "load_phase")));
        string unknown = PlaySeriesFormat.Line(5, default, point with { Load = LoadState.Unknown, GameReadBytes = null });
        Assert.Equal((string.Empty, "2700", string.Empty), (Cell(unknown, "game_read_bytes"), Cell(unknown, "game_ws_mib"), Cell(unknown, "load_phase")));
        Assert.Equal("loading", Cell(PlaySeriesFormat.Line(4, default, start with { Load = LoadState.Loading }), "load_phase"));
    }

    [Fact]
    public void OtherProcessWorkingSetTheBiggestGrowerAndTheYieldCountAreAddedAfterTheOldColumnsWhichKeepTheirPlace()
    {
        const string oldHeader = "t_s,frames,max_frame_ms,over50_n,over100_n,pauses_n,pause_max_ms,cpu_sys_pct,cpu_game_pct,cpu_service_pct,cpu_other1_name,cpu_other1_pct,cpu_other2_name,cpu_other2_pct,"
            + "avail_mib,standby57_reused_mib,page_reads_n,gpu_mib,gpu_game_mib,disk_read_n,disk_read_bytes,disk_read_mean_ms,disk_write_n,disk_write_bytes,disk_write_mean_ms,disk_queue,"
            + "write_anyvol_top_name,write_anyvol_top_bytes,service_ops,game_read_bytes,game_ws_mib,load_phase";
        Assert.Equal(oldHeader + ",other_ws_mib,ws_grow_top_name,ws_grow_top_mib,yield_applied_n,service_read_bytes,service_stream_requested_bytes,service_stream_accepted_bytes,"
            + "pagefile_write_pages_n,modified_mib,cpu_core_max_pct,cpu_dpc_pct,cpu_interrupt_pct,gpu_shared_mib,gpu_3d_pct,sysdisk_queue,sysdisk_read_mean_ms,sysdisk_write_mean_ms,"
            + "proc_write_game_bytes,proc_write_service_bytes,proc_write_system_bytes,proc_write_other_top_name,proc_write_other_top_bytes,proc_write_other_bytes,"
            + "net_recv_bytes,net_send_bytes,net_recv_packets_n,net_send_packets_n,frame_events_lost_n,net_events_lost_n,"
            + "cpu_other_top8,cpu_perf_pct,cpu_resident_pct,gpu_game_3d_pct,gpu_other_top_3d,gpu_other_top_mib", PlaySeriesFormat.Header); // 예전 열의 위치와 이름은 그대로

        var builder = new PlaySeriesBuilder();
        List<ProcessUsage> first = [new(100, "game.exe", 0, 0, 0, 2000 * Mib), new(200, "AsterCache.Service.exe", 0, 0, 0, 300 * Mib), new(300, "chrome.exe", 0, 0, 0, 500 * Mib), new(301, "chrome.exe", 0, 0, 0, 100 * Mib), new(400, "obs.exe", 0, 0, 0, 200 * Mib)];
        List<ProcessUsage> second = [new(100, "game.exe", 0, 0, 0, 2600 * Mib), new(200, "AsterCache.Service.exe", 0, 0, 0, 900 * Mib), new(300, "chrome.exe", 0, 0, 0, 650 * Mib), new(301, "chrome.exe", 0, 0, 0, 150 * Mib), new(400, "obs.exe", 0, 0, 0, 500 * Mib), new(600, "new.exe", 0, 0, 0, 80 * Mib)];

        PlaySeriesPoint start = builder.Next(Raw(0, 1000, first) with { YieldApplied = 5 }, [100], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, second) with { YieldApplied = 12 }, [100], [], []);

        Assert.Equal((null, null, null), (start.OtherWorkingSetMib, start.WsGrowName, start.YieldApplied)); // 앞의 값이 없는 첫 초
        Assert.Equal(1380L, point.OtherWorkingSetMib); // 게임과 서비스를 뺀 합 (650 + 150 + 500 + 80)
        Assert.Equal(("obs.exe", 300L * Mib), (point.WsGrowName, point.WsGrowBytes)); // chrome.exe 는 같은 이름을 합쳐 +200, 새 프로세스 new.exe 는 +80
        Assert.Equal(7L, point.YieldApplied);
        string line = PlaySeriesFormat.Line(9, default, point);
        Assert.Equal(("1380", "obs.exe", "300.0", "7"), (Cell(line, "other_ws_mib"), Cell(line, "ws_grow_top_name"), Cell(line, "ws_grow_top_mib"), Cell(line, "yield_applied_n")));

        PlaySeriesPoint shrink = builder.Next(Raw(0, 3000, [new(100, "game.exe", 0, 0, 0, 2600 * Mib), new(300, "chrome.exe", 0, 0, 0, 100 * Mib)]) with { YieldApplied = 3 }, [100], [], []);
        Assert.Equal((null, null), (shrink.YieldApplied, shrink.WsGrowName)); // 누계가 줄었으면 (조회 값이 바뀜) 차이를 적지 않고, 늘어난 프로세스가 없으면 이름이 빈 칸
        string quiet = PlaySeriesFormat.Line(10, default, shrink);
        Assert.Equal((string.Empty, string.Empty, string.Empty), (Cell(quiet, "ws_grow_top_name"), Cell(quiet, "ws_grow_top_mib"), Cell(quiet, "yield_applied_n")));
        Assert.Equal(PlaySeriesFormat.Header.Split(',').Length, PlaySeriesFormat.Line(11, default, null).Split(',').Length); // 시스템 값이 없는 초도 열 수가 같음
    }

    [Fact]
    public void TheSystemWideColumnsComeLastAreDifferencesBetweenTwoReadingsAndALostValueLeavesOnlyItsCellsEmpty()
    {
        string[] names = PlaySeriesFormat.Header.Split(',');
        Assert.Equal(["pagefile_write_pages_n", "modified_mib", "cpu_core_max_pct", "cpu_dpc_pct", "cpu_interrupt_pct", "gpu_shared_mib", "gpu_3d_pct", "sysdisk_queue", "sysdisk_read_mean_ms", "sysdisk_write_mean_ms"], names[^28..^18]);

        var builder = new PlaySeriesBuilder();
        ProcessorTime[] cores0 = [new(0, 1000, 0, 0), new(0, 1000, 0, 0)];
        ProcessorTime[] cores1 = [new(800, 2000, 10, 20), new(200, 2000, 30, 0)]; // 첫 프로세서는 1000 중 유휴 800, 둘째는 유휴 200
        PlaySeriesPoint start = builder.Next(Raw(0, 1000, []) with { SystemWide = new PlaySeriesSystemRaw(1000, 70, cores0, 600, 12.5, [Disk(2, 0, 0, 0, 0, 0, 0)]) }, [], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, []) with { SystemWide = new PlaySeriesSystemRaw(1500, 80, cores1, 650, 45.0, [Disk(2, 4096, 2, 1_000_000, 8192, 4, 1_600_000, queue: 3)]) }, [], [], []);

        string first = PlaySeriesFormat.Line(0, default, start);
        Assert.Equal((string.Empty, "70", string.Empty, string.Empty, string.Empty, "600", "12.5", string.Empty, string.Empty, string.Empty),
            (Cell(first, "pagefile_write_pages_n"), Cell(first, "modified_mib"), Cell(first, "cpu_core_max_pct"), Cell(first, "cpu_dpc_pct"), Cell(first, "cpu_interrupt_pct"),
                Cell(first, "gpu_shared_mib"), Cell(first, "gpu_3d_pct"), Cell(first, "sysdisk_queue"), Cell(first, "sysdisk_read_mean_ms"), Cell(first, "sysdisk_write_mean_ms"))); // 앞의 값이 없는 첫 초는 차이 칸만 빔

        string line = PlaySeriesFormat.Line(1, default, point);
        Assert.Equal(("500", "80", "80.0", "2.00", "1.00", "650", "45.0", "3", "50.00", "40.00"),
            (Cell(line, "pagefile_write_pages_n"), Cell(line, "modified_mib"), Cell(line, "cpu_core_max_pct"), Cell(line, "cpu_dpc_pct"), Cell(line, "cpu_interrupt_pct"),
                Cell(line, "gpu_shared_mib"), Cell(line, "gpu_3d_pct"), Cell(line, "sysdisk_queue"), Cell(line, "sysdisk_read_mean_ms"), Cell(line, "sysdisk_write_mean_ms"))); // 가장 바쁜 프로세서 80%, DPC 40 / 2000, 인터럽트 20 / 2000

        PlaySeriesPoint lost = builder.Next(Raw(0, 3000, []) with { SystemWide = new PlaySeriesSystemRaw(null, null, null, null, null, null) }, [], [], []);
        PlaySeriesPoint none = builder.Next(Raw(0, 4000, []), [], [], []); // 시스템 전체 값을 읽는 조회가 아예 없는 쪽
        foreach (PlaySeriesPoint empty in new[] { lost, none })
        {
            string text = PlaySeriesFormat.Line(2, default, empty);
            Assert.Equal(names.Length, text.Split(',').Length);
            Assert.All(text.Split(',')[^28..^18], cell => Assert.Equal(string.Empty, cell));
        }
    }

    [Fact]
    public void TheLastSixColumnsHoldTheEightBusiestOtherNamesTheCpuPerformanceTheResidentCpuAndThePerProcessGraphicsValues()
    {
        string[] names = PlaySeriesFormat.Header.Split(',');
        Assert.Equal(["cpu_other_top8", "cpu_perf_pct", "cpu_resident_pct", "gpu_game_3d_pct", "gpu_other_top_3d", "gpu_other_top_mib"], names[^6..]);

        var builder = new PlaySeriesBuilder();
        List<ProcessUsage> first = [new(0, "Idle", 0, 0), new(100, "game.exe", 0, 0), new(200, "AsterCache.Service.exe", 0, 0), new(250, "AsterCache.Resident.exe", 0, 0)];
        List<ProcessUsage> second = [new(0, "Idle", 0, 0), new(100, "game.exe", 0, 0), new(200, "AsterCache.Service.exe", 0, 0), new(250, "AsterCache.Resident.exe", 20, 0)];
        for (int i = 0; i < 9; i++)
        {
            first.Add(new(300 + i, $"p{i}.exe", 0, 0));
            second.Add(new(300 + i, $"p{i}.exe", 10 * (i + 1), 0));
        }

        var gpu = new PlayGpuProcesses(42.5, [("obs.exe", 30.0), ("chrome.exe", 5.5)], [("chrome.exe", 812), ("obs.exe", 300)]);
        _ = builder.Next(Raw(0, 1000, first), [100], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, second) with { SystemWide = new PlaySeriesSystemRaw(null, null, null, null, null, null, 87, gpu) }, [100], [], []);

        string line = PlaySeriesFormat.Line(1, default, point);
        Assert.Equal(names.Length, line.Split(',').Length);
        Assert.Equal("p8.exe=9.0|p7.exe=8.0|p6.exe=7.0|p5.exe=6.0|p4.exe=5.0|p3.exe=4.0|p2.exe=3.0|AsterCache.Resident.exe=2.0", Cell(line, "cpu_other_top8")); // 1000 틱 중 90, 80, ... 20
        Assert.Equal(("87", "2.00", "42.5", "obs.exe=30.0|chrome.exe=5.5", "chrome.exe=812|obs.exe=300"),
            (Cell(line, "cpu_perf_pct"), Cell(line, "cpu_resident_pct"), Cell(line, "gpu_game_3d_pct"), Cell(line, "gpu_other_top_3d"), Cell(line, "gpu_other_top_mib")));
        Assert.Equal(("p8.exe", "9.0"), (point.Other1!.Value.Name, point.Other1.Value.Pct.ToString("F1", CultureInfo.InvariantCulture))); // 기존 두 열은 그대로
    }

    [Fact]
    public void WithoutTheCountersOrOnTheSecondsBetweenReadingsTheNewColumnsAreEmptyAndTheInstanceNameGivesTheProcessNumber()
    {
        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, []), [], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, []) with { SystemWide = new PlaySeriesSystemRaw(null, null, null, null, null, null) }, [], [], []);

        string line = PlaySeriesFormat.Line(1, default, point);
        Assert.Equal(PlaySeriesFormat.Header.Split(',').Length, line.Split(',').Length);
        Assert.All(line.Split(',')[^6..], cell => Assert.Equal(string.Empty, cell));
        Assert.Equal(1234, DiskActivity.GpuSystemLoad.PidOf("pid_1234_luid_0x0_0x1_phys_0_eng_0_engtype_3D"));
        Assert.Equal(-1, DiskActivity.GpuSystemLoad.PidOf("luid_0x0"));
        Assert.Equal(-1, DiskActivity.GpuSystemLoad.PidOf("pid_x_luid"));
    }

    [Fact]
    public void AReadOverTheLimitTurnsOffOnlyThePerProcessGraphicsValuesForThePlayAndLogsOnce()
    {
        var log = new ListLog();
        var gate = new GpuProcessReadGate(log);

        Assert.Equal("slow", gate.Run(() => { Thread.Sleep(80); return "slow"; })); // 느린 읽기의 값은 버리지 않고 그다음부터 읽지 않음
        Assert.Null(gate.Run(() => "never"));
        Assert.Null(gate.Run(() => "never"));
        Assert.Contains("50 ms", Assert.Single(log.Lines), StringComparison.Ordinal);

        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, []), [], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, []) with { SystemWide = new PlaySeriesSystemRaw(1, 2, null, 3, 4.0, null, 90, null) }, [], [], []);
        string line = PlaySeriesFormat.Line(1, default, point);
        Assert.Equal(("90", "4.0", string.Empty), (Cell(line, "cpu_perf_pct"), Cell(line, "gpu_3d_pct"), Cell(line, "gpu_other_top_3d"))); // 나머지 값은 이어짐
    }

    [Fact]
    public void ABarOrEqualsSignInAProcessNameBecomesAnUnderscoreSoTheTopListsKeepTheirSeparators()
    {
        var gpu = new PlayGpuProcesses(1, [("a|b=c.exe", 2.0), ("d.exe", 1.0)], []);
        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, []), [], [], []);
        PlaySeriesPoint point = builder.Next(Raw(0, 2000, []) with { SystemWide = new PlaySeriesSystemRaw(null, null, null, null, null, null, null, gpu) }, [], [], []);

        Assert.Equal("a_b_c.exe=2.0|d.exe=1.0", Cell(PlaySeriesFormat.Line(1, default, point), "gpu_other_top_3d"));
    }

    [Fact]
    public void AValueThatCannotBeReadIsReportedOnceForAPlayWhateverTheNumberOfFailures()
    {
        var log = new ListLog();
        var warning = new PlaySeriesWarning(log);
        warning.Note("the 3D engine usage");
        warning.Note("the page file write count");
        warning.Note("the 3D engine usage");

        Assert.Contains("the 3D engine usage", Assert.Single(log.Lines), StringComparison.Ordinal);
        var next = new ListLog();
        new PlaySeriesWarning(next).Note("the 3D engine usage"); // 다음 플레이는 다시 한 번 알림
        _ = Assert.Single(next.Lines);
        new PlaySeriesWarning(null).Note("anything"); // 로그가 없어도 예외 없음
    }

    [Fact]
    public void TheEngineKeyIsTheSameForEveryProcessOfOneAdapterAndEngineAndDiffersByEngineAndAdapter()
    {
        static string Key(string name) => DiskActivity.GpuSystemLoad.EngineKey(name).ToString();

        Assert.Equal(Key("pid_1_luid_0x00000000_0x0000fa06_phys_0_eng_0_engtype_3D"), Key("pid_2_luid_0x00000000_0x0000fa06_phys_0_eng_0_engtype_3D"));
        Assert.NotEqual(Key("pid_1_luid_0x00000000_0x0000fa06_phys_0_eng_0_engtype_3D"), Key("pid_1_luid_0x00000000_0x0000fa06_phys_0_eng_1_engtype_3D")); // 같은 어댑터의 다른 엔진
        Assert.NotEqual(Key("pid_1_luid_0x00000000_0x0000fa06_phys_0_eng_0_engtype_3D"), Key("pid_1_luid_0x00000000_0x0000fb07_phys_0_eng_0_engtype_3D")); // 다른 어댑터
        Assert.Equal("no_marker", Key("no_marker")); // `_luid_` 가 없으면 이름 전체
    }

    [Fact]
    public void ACounterThatShrankIsADifferenceOnlyWhenItWrappedAround32BitsAndAResetLeavesTheCellEmpty()
    {
        Assert.Equal(500L, PlaySeriesBuilder.CounterDelta(1000, 1500));
        Assert.Equal(796L, PlaySeriesBuilder.CounterDelta(4_294_967_000u, 500)); // 32비트 순환: 2^32 - 4,294,967,000 + 500
        Assert.Null(PlaySeriesBuilder.CounterDelta(1_000_000, 5)); // 초기화 (앞 값이 범위 끝에 있지 않음)
        Assert.Null(PlaySeriesBuilder.CounterDelta(4_294_967_000u, 3_000_000_000u)); // 순환으로는 보기 어려운 감소

        var builder = new PlaySeriesBuilder();
        _ = builder.Next(Raw(0, 1000, []) with { SystemWide = new PlaySeriesSystemRaw(4_294_967_000u, null, null, null, null, null) }, [], [], []);
        PlaySeriesPoint wrapped = builder.Next(Raw(0, 2000, []) with { SystemWide = new PlaySeriesSystemRaw(500, null, null, null, null, null) }, [], [], []);
        PlaySeriesPoint increased = builder.Next(Raw(0, 3000, []) with { SystemWide = new PlaySeriesSystemRaw(900_000, null, null, null, null, null) }, [], [], []);
        PlaySeriesPoint afterReset = builder.Next(Raw(0, 4000, []) with { SystemWide = new PlaySeriesSystemRaw(5, null, null, null, null, null) }, [], [], []);
        Assert.Equal(796L, wrapped.Wide!.PagefileWritePages);
        Assert.Equal(899_500L, increased.Wide!.PagefileWritePages); // 500 에서 900,000 으로 늘어남
        Assert.Null(afterReset.Wide!.PagefileWritePages); // 900,000 에서 5 로 줄어든 초기화
    }

    [Fact]
    public void AnExistingFileWithAnotherHeaderIsNeverAppendedToAndTheRowsGoToANewFile()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        var probe = new PlaySeriesFile(folder, "Game", Start, new ListLog(), () => Start);
        _ = Directory.CreateDirectory(folder);
        string oldPath = Path.Combine(folder, probe.FileName);
        File.WriteAllText(oldPath, "t_s,frames\n1,2\n"); // 열이 다른 예전 파일이 같은 이름으로 있음

        var file = new PlaySeriesFile(folder, "Game", Start, new ListLog(), () => Start);
        file.AddRow("5,x");
        file.Close();

        Assert.Equal(["t_s,frames", "1,2"], Lines(oldPath)); // 예전 파일은 그대로
        Assert.NotEqual(probe.FileName, file.FileName);
        Assert.NotEqual(probe.FileStem, file.FileStem);
        Assert.Equal(Path.GetFileNameWithoutExtension(file.FileName), file.FileStem);
        Assert.Equal([PlaySeriesFormat.Header, "5,x"], Lines(Path.Combine(folder, file.FileName)));

        var same = new PlaySeriesFile(folder, "Game", Start.AddSeconds(30), new ListLog(), () => Start); // 머리줄이 같은 파일은 이어 씀
        File.WriteAllText(Path.Combine(folder, same.FileName), PlaySeriesFormat.Header + "\n1,a\n");
        same.AddRow("2,b");
        same.Close();
        Assert.Equal([PlaySeriesFormat.Header, "1,a", "2,b"], Lines(Path.Combine(folder, same.FileName)));
    }

    [Fact]
    public void DiagnosticRetentionAlsoKeepsTheTotalSizeUnderTheLimitAndAlwaysKeepsTheNewestPlayEvenWhenItIsHuge()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        long gib = 1L << 30;
        (int Day, long Bytes)[] plays = [(0, gib), (1, gib), (2, 3 * gib), (3, gib / 2)]; // 가장 최근 (3) 에 이어 3 GiB 를 더하면 한도 2 GiB 를 넘음
        foreach ((int day, long bytes) in plays)
        {
            string stem = PlaySeriesFile.StemFor("Big Game", Start.AddDays(day));
            using var stream = new FileStream(Path.Combine(folder, stem + FileEventLogStore.Suffix), FileMode.Create);
            stream.SetLength(bytes); // 값을 쓰지 않는 긴 파일 (디스크를 거의 쓰지 않음)
            File.WriteAllText(Path.Combine(folder, stem + ".reads.bin"), "r");
        }

        PlaySeriesFile.PruneDiagnosticFiles(folder, "Big Game");

        foreach ((int day, _) in plays)
        {
            string stem = PlaySeriesFile.StemFor("Big Game", Start.AddDays(day));
            Assert.Equal(day == 3, File.Exists(Path.Combine(folder, stem + FileEventLogStore.Suffix))); // 가장 최근 회만 남고, 3 GiB 회부터는 합계 한도 (2 GiB) 를 넘어 지움
            Assert.Equal(day == 3, File.Exists(Path.Combine(folder, stem + ".reads.bin"))); // 같은 회의 파일은 함께
        }
    }

    [Fact]
    public void DiagnosticRetentionUsesEscapedGameKeysAndKeepsEightCompletePlayStems()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        Assert.NotEqual(PlaySeriesFile.Key("Game X"), PlaySeriesFile.Key("Game_X"));
        string[] suffixes = [".reads.bin", PlayDiskIoFile.Suffix, LongFrameLog.Suffix];

        for (int i = 0; i < 9; i++)
        {
            string stem = PlaySeriesFile.StemFor("Game X", Start.AddDays(i));
            foreach (string suffix in suffixes)
            {
                File.WriteAllText(Path.Combine(folder, stem + suffix), i.ToString(CultureInfo.InvariantCulture));
            }
        }

        string other = PlaySeriesFile.StemFor("Game_X", Start) + PlayDiskIoFile.Suffix;
        File.WriteAllText(Path.Combine(folder, other), "other game");
        PlaySeriesFile.PruneDiagnosticFiles(folder, "Game X");

        for (int i = 0; i < 9; i++)
        {
            string stem = PlaySeriesFile.StemFor("Game X", Start.AddDays(i));
            foreach (string suffix in suffixes)
            {
                Assert.Equal(i > 0, File.Exists(Path.Combine(folder, stem + suffix)));
            }
        }

        Assert.Equal("other game", File.ReadAllText(Path.Combine(folder, other)));
    }

    [Fact]
    public void FilesWrittenUnderTheOldKeyRuleAreKeptToTheLimitWhenNoOtherGameSharesTheKey()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        string[] stamps = [.. Enumerable.Range(0, 9).Select(i => PlaySeriesFile.Stamp(Start.AddDays(i)))];
        foreach (string stamp in stamps)
        {
            File.WriteAllText(Path.Combine(folder, $"Lone_Game_{stamp}{PlayDiskIoFile.Suffix}"), "old"); // 옛 키: 밑줄을 한 개로 적음
        }

        PlaySeriesFile.PruneDiagnosticFiles(folder, "Lone_Game", ["Lone_Game"]);

        Assert.Equal(8, Directory.GetFiles(folder, "Lone_Game_*").Length);
        Assert.False(File.Exists(Path.Combine(folder, $"Lone_Game_{stamps[0]}{PlayDiskIoFile.Suffix}")));
    }

    [Fact]
    public void OldKeyFilesAreLeftAloneWhenAnotherKnownGameOwnsThatKey()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        for (int i = 0; i < 9; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"Pair_One_{PlaySeriesFile.Stamp(Start.AddDays(i))}{PlayDiskIoFile.Suffix}"), "other game");
        }

        PlaySeriesFile.PruneDiagnosticFiles(folder, "Pair_One", ["Pair One", "Pair_One"]); // 새 키 Pair_One 은 이름이 Pair_One 인 게임의 옛 키와 같음

        Assert.Equal(9, Directory.GetFiles(folder, "Pair_One_*").Length);
    }

    [Fact]
    public void OldKeyFilesAreNotTouchedWhenTheGameNamesCannotBePassed()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        for (int i = 0; i < 9; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"Lone_Game_{PlaySeriesFile.Stamp(Start.AddDays(i))}{PlayDiskIoFile.Suffix}"), "old");
        }

        PlaySeriesFile.PruneDiagnosticFiles(folder, "Lone_Game");

        Assert.Equal(9, Directory.GetFiles(folder, "Lone_Game_*").Length); // 이름 목록이 없으면 옛 키가 다른 게임의 것인지 몰라 건드리지 않음
    }

    [Fact]
    public void OldKeySeriesCsvFilesAreKeptToTheLimitWhenNoOtherGameSharesTheKey()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        string[] stamps = [.. Enumerable.Range(0, 9).Select(i => PlaySeriesFile.Stamp(Start.AddDays(i)))];
        foreach (string stamp in stamps)
        {
            File.WriteAllText(Path.Combine(folder, $"Lone_Game_{stamp}.csv"), "old"); // 옛 키: 밑줄을 한 개로 적음
            File.WriteAllText(Path.Combine(folder, $"Lone_Game_{stamp}.lists.csv"), "old");
        }

        PlaySeriesFile.PruneSeriesFiles(folder, "Lone_Game", ["Lone_Game"]);

        Assert.Equal(16, Directory.GetFiles(folder, "Lone_Game_*").Length);
        Assert.False(File.Exists(Path.Combine(folder, $"Lone_Game_{stamps[0]}.csv")));
        Assert.False(File.Exists(Path.Combine(folder, $"Lone_Game_{stamps[0]}.lists.csv")));
    }

    [Fact]
    public void OldKeySeriesCsvFilesAreLeftAloneWhenAnotherKnownGameOwnsThatKeyOrNamesAreMissing()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        for (int i = 0; i < 9; i++)
        {
            File.WriteAllText(Path.Combine(folder, $"Pair_One_{PlaySeriesFile.Stamp(Start.AddDays(i))}.csv"), "other game");
        }

        PlaySeriesFile.PruneSeriesFiles(folder, "Pair_One", ["Pair One", "Pair_One"]);
        PlaySeriesFile.PruneSeriesFiles(folder, "Pair_One", null);

        Assert.Equal(9, Directory.GetFiles(folder, "Pair_One_*").Length);
    }

    [Fact]
    public void TheSystemWideValuesAreReadSeparatelyAndAFailureThereLeavesTheOtherValuesAndEmptiesOnlyThose()
    {
        using var dir = new TempDir();
        var probe = new WideProbe();
        var file = new PlaySeriesFile(dir.Combine("play_series"), "Game", Start, new ListLog(), () => Start);
        using var recorder = new PlaySeriesRecorder(probe, file);

        PlaySeriesRaw before = recorder.Read([]);
        recorder.RefreshWide();
        PlaySeriesRaw after = recorder.Read([]);
        probe.Throw = true;
        _ = Assert.Throws<InvalidOperationException>(recorder.RefreshWide);
        PlaySeriesRaw failed = recorder.Read([]);

        Assert.Null(before.SystemWide); // 처음 읽을 때는 아직 읽어 둔 값이 없음 (기존 값은 그대로)
        Assert.Equal(7000L, before.AvailableMib);
        Assert.Equal(70L, after.SystemWide!.ModifiedMib);
        Assert.Null(failed.SystemWide); // 앞의 값을 다시 쓰지 않음
        Assert.Equal(7000L, failed.AvailableMib);
    }

    [Fact]
    public void NumbersUseAPointWhateverTheCurrentCulture()
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        try
        {
            var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone(); // 전역화 불변 모드에서도 쓸 수 있게 소수점이 쉼표인 문화권을 만듦
            comma.NumberFormat.NumberDecimalSeparator = ",";
            CultureInfo.CurrentCulture = comma;
            Assert.Equal("12,3", 12.34.ToString("F1", CultureInfo.CurrentCulture)); // 현재 문화권이 실제로 쉼표를 쓰는지 먼저 확인
            Assert.Equal("12.3", Cell(PlaySeriesFormat.Line(1, default, new PlaySeriesPoint(12.34, null, null, null, null, null, null, null, null, null, null, null, 0, string.Empty)), "cpu_sys_pct"));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }

    [Fact]
    public void TheListsLineHasFreeStandbyAndReusedMiBPerPriorityInTheHeaderOrder()
    {
        var lists = new MemoryPriorityLists([.. Enumerable.Range(0, 8).Select(i => (100L + i) * Mib)], [.. Enumerable.Range(0, 8).Select(i => (1000L + i) * Mib)], 30 * Mib);

        string[] cells = PlaySeriesFormat.ListsLine(30, lists).Split(',');

        Assert.Equal(PlaySeriesFormat.ListsHeader.Split(',').Length, cells.Length);
        Assert.Equal(["30", "30", "100", "101", "102", "103", "104", "105", "106", "107", "1000", "1001", "1002", "1003", "1004", "1005", "1006", "1007"], cells);
    }

    // ---- 파일 ----

    private static string[] Lines(string path) => File.ReadAllLines(path);

    [Fact]
    public void LinesAreAppendedOnlyWhenTheMinuteIsUpWithOneHeaderAndTheNameIsLoggedOnce()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        DateTimeOffset now = Start;
        var file = new PlaySeriesFile(dir.Combine("play_series"), "Call of Duty", Start, log, () => now);

        file.AddRow("1,a");
        file.FlushIfDue();
        Assert.False(Directory.Exists(dir.Combine("play_series"))); // 아직 한 번도 쓰지 않음 (1 분 전)

        now = Start.AddSeconds(61);
        file.AddRow("2,b");
        file.FlushIfDue();
        string path = Path.Combine(dir.Combine("play_series"), file.FileName);
        Assert.Equal([PlaySeriesFormat.Header, "1,a", "2,b"], Lines(path));

        file.AddRow("3,c");
        file.FlushIfDue(); // 직전 쓰기 뒤 1 분이 안 됨
        Assert.Equal(3, Lines(path).Length);

        file.AddListsRow("0,1");
        file.Close();
        file.AddRow("4,d"); // 닫은 뒤의 줄은 버림
        file.Close();

        Assert.Equal([PlaySeriesFormat.Header, "1,a", "2,b", "3,c"], Lines(path));
        Assert.Equal([PlaySeriesFormat.ListsHeader, "0,1"], Lines(Path.Combine(dir.Combine("play_series"), file.ListsFileName)));
        Assert.Matches(@"^Call_of_Duty_\d{8}-\d{6}\.csv$", file.FileName);
        Assert.Single(log.Lines, l => l.Contains("play record series:", StringComparison.Ordinal));
        Assert.Contains(file.FileName, log.Lines.Single(l => l.Contains("play record series:", StringComparison.Ordinal)));
    }

    [Fact]
    public void OnlyTheNewestEightPlaysOfAGameKeepTheirFilesTogetherWithTheListsFileAndOtherGamesAreUntouched()
    {
        using var dir = new TempDir();
        string folder = dir.Combine("play_series");
        _ = Directory.CreateDirectory(folder);
        for (int day = 1; day <= 10; day++)
        {
            string stamp = $"202611{day:00}-120000";
            File.WriteAllText(Path.Combine(folder, $"Game_{stamp}.csv"), "x");
            File.WriteAllText(Path.Combine(folder, $"Game_{stamp}.lists.csv"), "x");
        }

        File.WriteAllText(Path.Combine(folder, "Game_Two_20260101-000000.csv"), "x"); // 다른 게임 (키가 앞부분만 같음)
        File.WriteAllText(Path.Combine(folder, "Game_20261101-120000.txt"), "x");
        var file = new PlaySeriesFile(folder, "Game", new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 11, 21))), new ListLog(), () => Start);

        file.AddRow("1,a");
        file.Close();

        string[] kept = [.. new DirectoryInfo(folder).GetFiles().Select(f => f.Name).Order()];
        Assert.Contains("Game_Two_20260101-000000.csv", kept);
        Assert.Contains("Game_20261101-120000.txt", kept);
        string[] game = [.. kept.Where(n => n.StartsWith("Game_2026", StringComparison.Ordinal) && n.EndsWith(".csv", StringComparison.Ordinal))];
        Assert.Equal(8, game.Select(n => n.Split('.')[0]).Distinct().Count()); // 새 것 하나와 옛것 일곱
        Assert.DoesNotContain("Game_20261101-120000.csv", game);
        Assert.DoesNotContain("Game_20261103-120000.lists.csv", game); // 목록 파일도 같이 지워짐
        Assert.Contains("Game_20261104-120000.csv", game);
        Assert.Contains("Game_20261104-120000.lists.csv", game);
        Assert.Contains(file.FileName, game);
    }

    [Fact]
    public void AFolderThatCannotBeWrittenIsReportedOnceAndTheRowsAreDropped()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.Combine("play_series"), "this is a file, not a folder"); // 폴더를 만들 수 없음
        var log = new ListLog();
        var file = new PlaySeriesFile(dir.Combine("play_series"), "g", Start, log, () => Start);

        file.AddRow("1,a");
        file.Close();
        file.Close();

        Assert.Single(log.Lines, l => l.Contains("play series not written", StringComparison.Ordinal));
    }

    // ---- 서비스 동작 표시 ----

    [Fact]
    public void ActivityShowsWhatRanSinceTheLastReadOnceAndWhatIsStillRunningEveryTime()
    {
        var activity = new ServiceActivity();

        Assert.Equal(string.Empty, activity.Collect());
        using (activity.Enter(ServiceOp.Keep))
        {
            using (activity.Enter(ServiceOp.Keep)) // 같은 종류가 겹쳐 돌아도 하나로 표시하고 횟수를 셈
            {
            }

            using (activity.Enter(ServiceOp.StartTouch))
            {
            }

            Assert.Equal("touch+keep", activity.Collect()); // 끝난 touch 도 이 초에 돌았음
            Assert.Equal("keep", activity.Collect()); // 아직 돌고 있는 것만
        }

        Assert.Equal(string.Empty, activity.Collect()); // 끝났고 지난 호출이 이미 보여 줌
        using (activity.Enter(ServiceOp.Trim))
        {
        }

        using (activity.Enter(ServiceOp.Supplement))
        {
        }

        Assert.Equal("trim+supp", activity.Collect());
        Assert.Equal(string.Empty, activity.Collect());
    }

    // ---- 그래픽 메모리의 프로세스별 값 ----

    [Fact]
    public void GameProcessGraphicsMemoryIsTheSumOfTheCounterInstancesWhosePidIsAGamePid()
    {
        Dictionary<string, double> values = new()
        {
            ["pid_100_luid_0x00000000_0x0000fa06_phys_0"] = 2.0 * Mib,
            ["pid_101_luid_0x00000000_0x0000fa06_phys_0"] = 512.0 * Mib,
            ["pid_1000_luid_0x00000000_0x0000fa06_phys_0"] = 900.0 * Mib, // 번호가 앞부분만 같은 다른 프로세스
            ["pid_x_luid"] = 5.0 * Mib,
            ["other"] = 7.0 * Mib,
        };

        Assert.Equal(514, DiskActivity.GpuProcessMemory.SumMib(values, [100, 101, 7]));
        Assert.Equal(0, DiskActivity.GpuProcessMemory.SumMib(values, []));
    }

    // ---- 표본 확인의 위치 고르기 ----

    private static readonly ReadOp[] ProbeList = [new(@"D:\a\1.bin", 0, 10 * Mib), new(@"D:\a\2.bin", 0, 10 * Mib), new(@"D:\a\1.bin", 50 * Mib + 4096, 10 * Mib)];

    [Fact]
    public void SixteenSamplesSitInTheMiddleOfEqualSlicesOfTheWholeListAndStayInsideOneRange()
    {
        IReadOnlyList<(ReadOp Op, long Offset)> picks = KeepProbe.Pick(ProbeList);

        Assert.Equal(16, picks.Count);
        Assert.Equal(Enumerable.Range(0, 16).Select(i => (long)((i + 0.5) * 30 * Mib / 16)), picks.Select(p => p.Offset)); // 목록 위치: 칸의 한가운데
        Assert.All(picks, p => Assert.InRange(p.Op.Length, 1, StandbyTouch.ProbeBytes));
        Assert.All(picks, p => Assert.Contains(ProbeList, r => r.Path == p.Op.Path && p.Op.Offset >= r.Offset && p.Op.Offset + p.Op.Length <= r.Offset + r.Length));
        Assert.Equal((5, 6, 5), (picks.Count(p => p.Op.Path == ProbeList[0].Path && p.Op.Offset < 10 * Mib), picks.Count(p => p.Op.Path == ProbeList[1].Path), picks.Count(p => p.Op.Offset >= 50 * Mib))); // 세 범위에 5, 6, 5 곳
        Assert.Equal(0, picks[0].Op.Offset % StandbyTouch.ProbeBytes); // 범위 시작이 64 KiB 배수이면 표본도 64 KiB 배수
    }

    [Fact]
    public void ASampleInsideAShortRangeIsCutToTheRangeAndAnEmptyListHasNoSamples()
    {
        IReadOnlyList<(ReadOp Op, long Offset)> picks = KeepProbe.Pick([new ReadOp(@"D:\a\s.bin", 100, 5000)], 2);

        Assert.Equal([new ReadOp(@"D:\a\s.bin", 100, 5000), new ReadOp(@"D:\a\s.bin", 100, 5000)], picks.Select(p => p.Op));
        Assert.Empty(KeepProbe.Pick([]));
        Assert.Empty(KeepProbe.Pick([new ReadOp(@"D:\a\z.bin", 0, 0)]));
    }

    [Fact]
    public void TheDescriptionCountsSamplesBelowTheMissThresholdAsInMemoryAndSaysHowManyWereNotProbed()
    {
        (ReadOp Op, long Offset)[] picks = [(ProbeList[0], 1 * Mib), (ProbeList[0], 211 * Mib), (ProbeList[0], 422 * Mib), (ProbeList[0], 600 * Mib), (ProbeList[0], 700 * Mib)];

        Assert.Equal("probe 2/4 in memory (positions 1 422 MiB of 3386 MiB), 1 not probed", KeepProbe.Describe(picks, [0, KeepProbe.MissFaults, 1, 7, -1], 3386 * Mib)); // 잡음 +1 은 메모리에 있음, 2 이상은 디스크
        Assert.Equal("probe 0/2 in memory (none of 100 MiB)", KeepProbe.Describe(picks[..2], [2, 3], 100 * Mib));
    }

    // ---- 설정 ----

    [Fact]
    public void PlaySeriesDefaultsToOnIsReadAndRejectsBadValues()
    {
        Assert.True(ParsePlay(null).Series);
        Assert.True(ParsePlay("{}").Series);
        Assert.False(ParsePlay("""{"series":false}""").Series);
        Assert.True(ParsePlay("""{"series":true,"frame_times":false}""").Series);
        Assert.Throws<SettingsException>(() => ParsePlay("""{"series":"yes"}"""));
    }

    private static PlaySettings ParsePlay(string? play)
    {
        var root = new JsonObject { ["games"] = new JsonArray() };
        if (play is not null)
        {
            root["play"] = JsonNode.Parse(play);
        }

        return SettingsStore.Parse(root.ToJsonString(), @"C:\ProgramData\AsterCache\plans").Play;
    }

    // ---- 서비스 연결 (가짜 프레임 세션·가짜 조회) ----

    private static PlayRecorder Recorder(TempDir dir, ListLog log, DiskCounter counter, FakeFrames frames, Func<IPlaySeriesProbe?> openSeries, Func<bool>? enabled = null, Func<GameSettings, string?>? blocker = null, Func<IPlaySystemProbe?>? openSystem = null, DiskRequestRegistry? diskRequests = null) =>
        new(dir.Combine("play_samples.json"), log, _ => counter, () => 8192, TimeSpan.FromMilliseconds(10), openFrames: (_, _) => frames, frameBlocker: blocker ?? (_ => null), openSystem: openSystem,
            openSeries: _ => openSeries(), seriesDirectory: dir.Combine("play_series"), seriesEnabled: enabled, diskRequests: diskRequests);

    private static async Task<GameSettings> Play(PlayRecorder recorder, DiskCounter counter, string name, int pid, int reads = 4, bool paused = false)
    {
        GameSettings game = Games.Make(name, name + ".exe") with { Paused = paused };
        Assert.True(recorder.ObserveStart(game, new ProcessStart(pid, game.ExeNames[0], Stopwatch.GetTimestamp()), null));
        await counter.WaitForReadsGreaterThanAsync(reads);
        Assert.True(counter.Reads > reads, "the sampling loop did not run");
        recorder.EndSession(game.Name);
        return game;
    }

    private static string[] SeriesFiles(TempDir dir, string suffix) => Directory.Exists(dir.Combine("play_series")) ? Directory.GetFiles(dir.Combine("play_series"), "*" + suffix) : [];

    [Fact]
    public async Task EverySecondOfAPlayGetsOneLineWithTheFrameSecondTheSystemValuesAndTheServiceActivityAndTheOldRecordIsUnchanged()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        frames.Seconds.Add(new FrameSecond(0, 100, 62.5, 1, 1));
        frames.Seconds.Add(new FrameSecond(3, 55, 16.7, 0, 0)); // 표본이 없던 초 (시험은 1 초도 안 돎): 프레임 값만 있는 줄
        var probe = new FakeSeries();
        PlayRecorder recorder = Recorder(dir, log, counter, frames, () => probe, openSystem: () => new FakeSystem());

        GameSettings game = await Play(recorder, counter, "Series Game", 34);
        Assert.False(probe.GraphicsStopped); // 프레임이 막히지 않은 게임은 그래픽 카운터를 그대로 씀

        string[] files = SeriesFiles(dir, ".csv");
        string main = Assert.Single(files, f => !f.EndsWith(".lists.csv", StringComparison.Ordinal));
        string lists = Assert.Single(files, f => f.EndsWith(".lists.csv", StringComparison.Ordinal));
        string[] lines = Lines(main);
        Assert.Equal(PlaySeriesFormat.Header, lines[0]);
        string second0 = Assert.Single(lines, l => l.StartsWith("0,", StringComparison.Ordinal));
        Assert.Equal(("100", "62.5", "1", "1"), (Cell(second0, "frames"), Cell(second0, "max_frame_ms"), Cell(second0, "over50_n"), Cell(second0, "over100_n")));
        Assert.Equal(("50.0", "20.0", "1.0", "obs.exe", "10.0"), (Cell(second0, "cpu_sys_pct"), Cell(second0, "cpu_game_pct"), Cell(second0, "cpu_service_pct"), Cell(second0, "cpu_other1_name"), Cell(second0, "cpu_other1_pct")));
        Assert.Equal(("7000", "6128", "3000", "keep"), (Cell(second0, "avail_mib"), Cell(second0, "gpu_mib"), Cell(second0, "gpu_game_mib"), Cell(second0, "service_ops"))); // 어댑터 전체는 이미 읽는 시스템 값 (6128), 게임 몫은 조회 값
        Assert.Equal(("5", "1024", "0.10", "3", "2048", "0.10"), (Cell(second0, "disk_read_n"), Cell(second0, "disk_read_bytes"), Cell(second0, "disk_read_mean_ms"), Cell(second0, "disk_write_n"), Cell(second0, "disk_write_bytes"), Cell(second0, "disk_write_mean_ms")));
        Assert.Equal(("obs.exe", "4096"), (Cell(second0, "write_anyvol_top_name"), Cell(second0, "write_anyvol_top_bytes")));
        string second3 = Assert.Single(lines, l => l.StartsWith("3,", StringComparison.Ordinal));
        Assert.Equal(("55", "16.7", string.Empty), (Cell(second3, "frames"), Cell(second3, "max_frame_ms"), Cell(second3, "cpu_sys_pct")));
        Assert.Equal(PlaySeriesFormat.ListsHeader, Lines(lists)[0]);
        Assert.StartsWith("0,", Lines(lists)[1]); // 처음 부를 때 한 줄
        Assert.Contains(34, probe.Pids); // 서비스가 이미 아는 게임 프로세스 번호만 넘김
        Assert.True(probe.Disposed);
        Assert.Single(log.Lines, l => l.Contains("play record series: Series_Game_", StringComparison.Ordinal) && l.EndsWith(".csv", StringComparison.Ordinal));

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(dir.Combine("play_samples.json")));
        JsonElement sample = json.RootElement.GetProperty("games").GetProperty(game.Name).EnumerateArray().Last();
        Assert.Equal(62.5, sample.GetProperty("frameSeconds").EnumerateArray().First().GetProperty("maxMs").GetDouble()); // 끊긴 초 목록은 그대로
        Assert.Equal("complete", sample.GetProperty("status").GetString());
        Assert.False(sample.TryGetProperty("seriesFile", out _)); // 기존 기록의 내용은 늘리지 않음
    }

    [Fact]
    public async Task TheNetworkColumnsTheFrameIntervalFileAndTheStartStateOfAPlayReachTheRecordFiles()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        long start = Stopwatch.GetTimestamp();
        var frames = new FakeFrames();
        frames.Seconds.Add(new FrameSecond(0, 3, 20, 0, 0, Intervals: [new FrameInterval(start + (Stopwatch.Frequency / 10), Stopwatch.Frequency / 60), new FrameInterval(start + (Stopwatch.Frequency / 5), Stopwatch.Frequency / 30)]));
        var network = new FakeNetwork();
        network.Seconds.Add(new NetworkSecond(0, 5000, 700, 6, 4));
        var recorder = new PlayRecorder(dir.Combine("play_samples.json"), log, _ => counter, () => 8192, TimeSpan.FromMilliseconds(10), openFrames: (_, _) => frames, frameBlocker: _ => null,
            openSeries: _ => new FakeSeries(), seriesDirectory: dir.Combine("play_series"), openNetwork: (_, _) => network, interventionFree: _ => true);
        GameSettings game = Games.Make("Network Game", "Network Game.exe");
        Assert.True(recorder.ObserveStart(game, new ProcessStart(61, game.ExeNames[0], start), null));
        await counter.WaitForReadsGreaterThanAsync(4);
        recorder.EndSession(game.Name);

        string main = Assert.Single(SeriesFiles(dir, ".csv"), f => !f.EndsWith(".lists.csv", StringComparison.Ordinal));
        string second0 = Assert.Single(Lines(main), l => l.StartsWith("0,", StringComparison.Ordinal));
        Assert.Equal(("5000", "700", "6", "4"), (Cell(second0, "net_recv_bytes"), Cell(second0, "net_send_bytes"), Cell(second0, "net_recv_packets_n"), Cell(second0, "net_send_packets_n")));
        Assert.Equal(("0", "0"), (Cell(second0, "frame_events_lost_n"), Cell(second0, "net_events_lost_n")));
        Assert.Equal(PlaySeriesFormat.Header.Split(',').Length, second0.Split(',').Length);
        Assert.True(network.Disposed);
        Assert.Contains(61, network.Processes); // 게임 프로세스 번호를 네트워크 세션에도 알림

        FrameIntervalLog intervals = FrameIntervalFile.Read(Assert.Single(SeriesFiles(dir, FrameIntervalFile.Suffix)));
        Assert.Equal([100_000L, 200_000], intervals.Rows.Select(r => r.EndUs));
        Assert.Equal([16_666u, 33_333], intervals.Rows.Select(r => r.DeltaUs));

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(dir.Combine("play_samples.json")));
        JsonElement sample = json.RootElement.GetProperty("games").GetProperty(game.Name).EnumerateArray().Last();
        Assert.True(sample.GetProperty("interventionFree").GetBoolean());
        Assert.Equal((828L, 30L, 0L), (sample.GetProperty("startStandbyMib").GetInt64(), sample.GetProperty("startFreeZeroMib").GetInt64(), sample.GetProperty("networkEventsLost").GetInt64()));
    }

    [Fact]
    public async Task TheFrameAndNetworkSessionsAreStoppedBeforeTheLastSecondsAreSettledSoEventsDeliveredDuringTheStopAreKept()
    {
        using var dir = new TempDir();
        using var counter = new DiskCounter();
        var frames = new FakeFrames { OnStop = f => f.Seconds.Add(new FrameSecond(0, 7, 20, 0, 0)) }; // 정지 중에 도착한 마지막 이벤트
        var network = new FakeNetwork { OnStop = n => n.Seconds.Add(new NetworkSecond(0, 1234, 0, 1, 0)) };
        var recorder = new PlayRecorder(dir.Combine("play_samples.json"), new ListLog(), _ => counter, () => 8192, TimeSpan.FromMilliseconds(10), openFrames: (_, _) => frames, frameBlocker: _ => null,
            openSeries: _ => new FakeSeries(), seriesDirectory: dir.Combine("play_series"), openNetwork: (_, _) => network);

        _ = await Play(recorder, counter, "Stop Order Game", 63);

        string main = Assert.Single(SeriesFiles(dir, ".csv"), f => !f.EndsWith(".lists.csv", StringComparison.Ordinal));
        string second0 = Assert.Single(Lines(main), l => l.StartsWith("0,", StringComparison.Ordinal));
        Assert.Equal(("7", "1234"), (Cell(second0, "frames"), Cell(second0, "net_recv_bytes")));
    }

    [Fact]
    public async Task APlayWhoseNetworkSessionCannotOpenKeepsTheFrameRecordAndLeavesTheNetworkColumnsEmpty()
    {
        using var dir = new TempDir();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        frames.Seconds.Add(new FrameSecond(0, 100, 62.5, 1, 1));
        var recorder = new PlayRecorder(dir.Combine("play_samples.json"), new ListLog(), _ => counter, () => 8192, TimeSpan.FromMilliseconds(10), openFrames: (_, _) => frames, frameBlocker: _ => null,
            openSeries: _ => new FakeSeries(), seriesDirectory: dir.Combine("play_series"), openNetwork: (_, _) => throw new InvalidOperationException("no network session"));

        _ = await Play(recorder, counter, "No Network Game", 62);

        string main = Assert.Single(SeriesFiles(dir, ".csv"), f => !f.EndsWith(".lists.csv", StringComparison.Ordinal));
        string second0 = Assert.Single(Lines(main), l => l.StartsWith("0,", StringComparison.Ordinal));
        Assert.Equal(("100", string.Empty, string.Empty), (Cell(second0, "frames"), Cell(second0, "net_recv_bytes"), Cell(second0, "net_events_lost_n")));
    }

    [Fact]
    public async Task ALongFrameOfAPlayWithADiskRecordGetsOneIncompleteRowWhenThePlayEndsBeforeTheDeferralAndLeavesTheRingToItsOwner()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        long now = Stopwatch.GetTimestamp();
        var registry = new DiskRequestRegistry();
        PlayRecorder recorder = Recorder(dir, log, counter, frames, () => new FakeSeries(), diskRequests: registry);
        GameSettings game = Games.Make("Long Frame Game", "Long Frame Game.exe");
        Assert.True(recorder.ObserveStart(game, new ProcessStart(41, game.ExeNames[0], now), null));
        PlayIdentity identity = Assert.IsType<PlayIdentity>(recorder.SessionIdentity(game.Name)); // 고리는 게임 이름이 아니라 플레이 식별자로 연결됨
        DiskRequestRing ring = registry.Open(identity.SessionId);
        ring.Begin(now - (2 * Stopwatch.Frequency));
        ring.Add(true, now - (Stopwatch.Frequency * 65 / 100), Stopwatch.Frequency / 10, 4096); // 긴 프레임 (1 초 전부터 0.3 초) 에 걸친 쓰기
        frames.Seconds.Add(new FrameSecond(0, 100, 300, 1, 1, LongFrames: [new LongFrame(now - Stopwatch.Frequency, now - (Stopwatch.Frequency * 7 / 10))]));
        await counter.WaitForReadsGreaterThanAsync(4);
        Assert.True(counter.Reads > 4, "the sampling loop did not run");
        _ = recorder.EndSession(game.Name);

        string file = Assert.Single(SeriesFiles(dir, ".longframes.csv"));
        string[] lines = Lines(file);
        Assert.Equal(LongFrameLog.Header, lines[0]);
        Assert.Equal("1", lines[1].Split(',')[7]); // write_n
        Assert.Equal("4096", lines[1].Split(',')[8]); // write_bytes
        Assert.Equal("incomplete", lines[1].Split(',')[4]); // 플레이가 미룬 시간 (10 초) 안에 끝나서 확인을 마치지 못함
        Assert.Single(log.Lines, l => l.Contains("long frames (100 ms or more): 1", StringComparison.Ordinal) && l.Contains("write overlapped 1", StringComparison.Ordinal));
        Assert.Same(ring, registry.TryGet(identity.SessionId)); // ETW 세션 소유자가 닫고 뺍니다.
    }

    [Fact]
    public async Task OnePresentWithoutAConfirmedIntervalIsMarkedNotMeasuredWhenPlaySeriesIsDisabled()
    {
        using var dir = new TempDir();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        frames.Seconds.Add(new FrameSecond(0, 1, 16.7, 0, 0));
        var registry = new DiskRequestRegistry();
        PlayRecorder recorder = Recorder(dir, new ListLog(), counter, frames, () => new FakeSeries(), enabled: () => false, diskRequests: registry);
        GameSettings game = Games.Make("Diagnostic Game", "Diagnostic Game.exe");
        Assert.True(recorder.ObserveStart(game, new ProcessStart(43, game.ExeNames[0], Stopwatch.GetTimestamp()), null));
        PlayIdentity identity = Assert.IsType<PlayIdentity>(recorder.SessionIdentity(game.Name));
        DiskRequestRing ring = registry.Open(identity.SessionId, diskReadLogOnly: true);
        ring.Begin(identity.Origin.StartedTick);
        await counter.WaitForReadsGreaterThanAsync(4);
        Assert.True(counter.Reads > 4, "the sampling loop did not run");
        _ = recorder.EndSession(game.Name);

        Assert.True(LongFrameLog.StagePending(dir.Combine("play_series"), identity.SessionId, ring, CancellationToken.None, "game exit"));
        string staged = LongFrameLog.StagePath(dir.Combine("play_series"), identity.SessionId);
        string[] rows = Lines(staged);
        Assert.Equal(LongFrameLog.Header, rows[0]);
        Assert.Contains(rows, row => row.Split(',')[4] == "not_measured");
        string[] marker = Assert.Single(rows, row => row.Split(',')[4] == "not_measured").Split(',');
        Assert.Equal("0", marker[18]);
        Assert.Equal("game exit", marker[19]);
        Assert.DoesNotContain(Directory.GetFiles(dir.Combine("play_series"), "*.csv"),
            f => !f.EndsWith(LongFrameLog.Suffix, StringComparison.Ordinal) && !f.EndsWith(".lists.csv", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProcessNumberThatDisappearsFromTheRunningListIsEndedForTheFrameCountAndALaterStartOfTheSameNumberBeginsANewOne()
    {
        using var dir = new TempDir();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        PlayRecorder recorder = Recorder(dir, new ListLog(), counter, frames, () => new FakeSeries());
        GameSettings game = Games.Make("Pid Game", "Pid Game.exe");
        long first = Stopwatch.GetTimestamp();

        Assert.True(recorder.ObserveStart(game, new ProcessStart(41, game.ExeNames[0], first), null));
        await frames.ProcessAdded.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains((41, first), frames.Added); // 프레임 세션이 열릴 때 알려진 시작 시각을 함께 넘김
        _ = recorder.ObserveExisting(game, [42]); // 지금 실행 중인 번호는 42 뿐: 41 은 끝남
        Assert.Contains(frames.Ended, e => e.Pid == 41);
        Assert.DoesNotContain(frames.Ended, e => e.Pid == 42);

        long second = Stopwatch.GetTimestamp();
        Assert.True(recorder.ObserveStart(game, new ProcessStart(41, game.ExeNames[0], second), null)); // 같은 번호를 새 프로세스 (실행 파일이 바뀌는 게임) 가 씀
        Assert.Contains((41, second), frames.Added);
        recorder.EndSession(game.Name);
    }

    [Fact]
    public async Task APlayWithoutADiskRecordLeavesNoLongFramesFileAndNoLogLine()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        long now = Stopwatch.GetTimestamp();
        frames.Seconds.Add(new FrameSecond(0, 100, 300, 1, 1, LongFrames: [new LongFrame(now - Stopwatch.Frequency, now - (Stopwatch.Frequency * 7 / 10))]));
        PlayRecorder recorder = Recorder(dir, log, counter, frames, () => new FakeSeries(), diskRequests: new DiskRequestRegistry()); // 고리를 연 세션이 없음

        _ = await Play(recorder, counter, "No Ring Game", 42);

        Assert.Empty(SeriesFiles(dir, ".longframes.csv"));
        Assert.DoesNotContain(log.Lines, l => l.Contains("long frames", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnreadableSystemValueOnlyEmptiesItsCellsAndTheSessionIsStillRecorded()
    {
        using var dir = new TempDir();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        frames.Seconds.Add(new FrameSecond(0, 100, 62.5, 1, 1));
        var probe = new FakeSeries { Throw = true };
        PlayRecorder recorder = Recorder(dir, new ListLog(), counter, frames, () => probe);

        GameSettings game = await Play(recorder, counter, "throws", 35);

        string second0 = Assert.Single(Lines(Assert.Single(SeriesFiles(dir, ".csv"), f => !f.EndsWith(".lists.csv", StringComparison.Ordinal))), l => l.StartsWith("0,", StringComparison.Ordinal));
        Assert.Equal(("100", string.Empty, string.Empty), (Cell(second0, "frames"), Cell(second0, "cpu_sys_pct"), Cell(second0, "disk_read_n")));
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(dir.Combine("play_samples.json")));
        Assert.Equal("complete", json.RootElement.GetProperty("games").GetProperty(game.Name).EnumerateArray().Last().GetProperty("status").GetString());
    }

    [Fact]
    public async Task AFailureWhileBuildingSecondsStopsOnlyTheSeriesAndTheRestOfThePlayRecordIsKept()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        frames.Seconds.Add(new FrameSecond(0, 100, 62.5, 1, 1));
        var probe = new FakeSeries { BadRaw = true }; // 프로세스 목록이 null 이라 Point 가 예외를 던짐
        PlayRecorder recorder = Recorder(dir, log, counter, frames, () => probe);

        GameSettings game = await Play(recorder, counter, "badraw", 38);

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(dir.Combine("play_samples.json")));
        JsonElement sample = json.RootElement.GetProperty("games").GetProperty(game.Name).EnumerateArray().Last();
        Assert.Equal("complete", sample.GetProperty("status").GetString()); // MarkUnavailable 로 끊기지 않음
        Assert.Equal(62.5, sample.GetProperty("frameSeconds").EnumerateArray().First().GetProperty("maxMs").GetDouble());
        Assert.Single(log.Lines, l => l.Contains("play series stopped (NullReferenceException)", StringComparison.Ordinal)); // 한 번만 알림
        Assert.True(counter.Reads > 4);
    }

    [Fact]
    public async Task ASwitchedOffSeriesOpensNothingAndWritesNothingEvenWhenTheGateBlocksFrameTimes()
    {
        using var off = new TempDir();
        using var offCounter = new DiskCounter();
        int opened = 0;
        PlayRecorder disabled = Recorder(off, new ListLog(), offCounter, new FakeFrames(), () =>
        {
            opened++;
            return new FakeSeries();
        }, enabled: () => false);
        _ = await Play(disabled, offCounter, "off", 36);

        using var blocked = new TempDir();
        using var blockedCounter = new DiskCounter();
        PlayRecorder gated = Recorder(blocked, new ListLog(), blockedCounter, new FakeFrames(), () =>
        {
            opened++;
            return new FakeSeries();
        }, enabled: () => false, blocker: _ => "anti-cheat"); // play.series 가 꺼지면 게이트에 막힌 게임도 열지 않음
        _ = await Play(gated, blockedCounter, "gated", 37);

        using var frameOff = new TempDir();
        using var frameOffCounter = new DiskCounter();
        PlayRecorder framesOff = new(frameOff.Combine("play_samples.json"), new ListLog(), _ => frameOffCounter, () => 8192, TimeSpan.FromMilliseconds(10), openFrames: (_, _) => new FakeFrames(), frameEnabled: () => false,
            openSeries: _ =>
            {
                opened++;
                return new FakeSeries();
            }, seriesDirectory: frameOff.Combine("play_series")); // 프레임 설정이 꺼진 플레이는 전과 같이 초 단위 기록도 없음 (게이트에 막힌 게임만 프레임 없이 이어 감)
        _ = await Play(framesOff, frameOffCounter, "frames off", 43);

        Assert.Equal(0, opened);
        Assert.False(Directory.Exists(off.Combine("play_series")));
        Assert.False(Directory.Exists(blocked.Combine("play_series")));
        Assert.False(Directory.Exists(frameOff.Combine("play_series")));
    }

    [Fact]
    public async Task AGameWhoseFrameTimesTheGateBlocksStillGetsOneLineEverySecondWithEmptyFrameCellsAndOnlySystemWideValues()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var probe = new FakeSeries { Wide = new PlaySeriesSystemRaw(1, 70, null, 4096, 55.0, null) };
        List<bool> graphicsAllowed = [];
        int framesOpened = 0;
        int systemOpened = 0;
        var recorder = new PlayRecorder(dir.Combine("play_samples.json"), log, _ => counter, () => 8192, TimeSpan.FromMilliseconds(10),
            openFrames: (_, _) =>
            {
                framesOpened++;
                return new FakeFrames();
            }, frameBlocker: _ => "anti-cheat", openSystem: () =>
            {
                systemOpened++;
                return new FakeSystem();
            }, openSeries: graphics =>
            {
                graphicsAllowed.Add(graphics);
                return probe;
            }, seriesDirectory: dir.Combine("play_series"));

        GameSettings game = await Play(recorder, counter, "Series Game", 34, reads: 150);

        string main = Assert.Single(SeriesFiles(dir, ".csv"), f => !f.EndsWith(".lists.csv", StringComparison.Ordinal));
        string[] lines = Lines(main);
        Assert.Equal(PlaySeriesFormat.Header, lines[0]); // 열 순서와 이름은 그대로
        string[] rows = lines[1..];
        Assert.True(rows.Length >= 2, "expected one row per second");
        Assert.Equal(rows.Length, rows.Select(r => r.Split(',')[0]).Distinct().Count()); // 초마다 한 줄
        Assert.All(rows, r => Assert.All(["frames", "max_frame_ms", "over50_n", "over100_n", "pauses_n", "pause_max_ms"], c => Assert.Equal(string.Empty, Cell(r, c))));
        string later = rows.Last(r => !r.StartsWith("0,", StringComparison.Ordinal));
        Assert.Equal(("50.0", "20.0", "1.0", "obs.exe"), (Cell(later, "cpu_sys_pct"), Cell(later, "cpu_game_pct"), Cell(later, "cpu_service_pct"), Cell(later, "cpu_other1_name")));
        Assert.Equal(("7000", "5", "1024", "70"), (Cell(later, "avail_mib"), Cell(later, "disk_read_n"), Cell(later, "disk_read_bytes"), Cell(later, "modified_mib")));
        Assert.All(rows, r => Assert.All(["gpu_mib", "gpu_game_mib", "gpu_shared_mib", "gpu_3d_pct"], c => Assert.Equal(string.Empty, Cell(r, c)))); // 그래픽 칸은 모두 빔
        Assert.Equal([false], graphicsAllowed); // 그래픽 성능 카운터를 열어도 된다고 알리지 않음
        Assert.True(probe.GraphicsStopped); // 읽는 쪽도 그래픽을 멈춤 (플레이 도중 막힌 경우를 위한 경로)
        Assert.Equal(0, systemOpened); // 그래픽 메모리를 읽는 시스템 조회도 열지 않음
        Assert.Equal(0, framesOpened); // 프레임 조회는 열리지 않음
        Assert.Empty(probe.Pids); // 게임 프로세스 번호는 조회 인자로 넘기지 않음 (그래픽 메모리 몫 조회가 쓰는 번호)
        Assert.True(probe.Disposed);
        Assert.Single(log.Lines, l => l.Contains("Series Game: play record series without frame values", StringComparison.Ordinal));
        Assert.Single(log.Lines, l => l.Contains("Series Game: CPU outside the game and the service over this play (core-seconds): obs.exe", StringComparison.Ordinal)); // 종료 줄의 게임 밖 CPU 상위 목록

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(dir.Combine("play_samples.json")));
        JsonElement sample = json.RootElement.GetProperty("games").GetProperty(game.Name).EnumerateArray().Last();
        Assert.Equal("blocked", sample.GetProperty("frameStatus").GetString()); // 기존 기록은 전과 같음
        Assert.False(sample.TryGetProperty("frameSeconds", out JsonElement seconds) && seconds.ValueKind == JsonValueKind.Array && seconds.GetArrayLength() > 0);
    }

    [Fact]
    public async Task WhenAGuardedGameStartsMidPlayEveryOpenGraphicsCounterIsClosedAndNothingGraphicalIsReadAfterwards()
    {
        using var dir = new TempDir();
        using var counter = new DiskCounter();
        var probe = new FakeSeries();
        var system = new CountingSystem();
        var recorder = new PlayRecorder(dir.Combine("play_samples.json"), new ListLog(), _ => counter, () => 8192, TimeSpan.FromMilliseconds(10),
            openFrames: (_, _) => new FakeFrames(), frameBlocker: g => g.Name == "Guarded" ? "vanguard" : null, isTraceBlocked: g => g.Name == "Guarded",
            openSystem: () => system, openSeries: _ => probe, seriesDirectory: dir.Combine("play_series"));
        GameSettings game = Games.Make("Mid Game", "Mid Game.exe");
        GameSettings guarded = Games.Make("Guarded", "Guarded.exe");
        Assert.True(recorder.ObserveStart(game, new ProcessStart(34, game.ExeNames[0], Stopwatch.GetTimestamp()), null));
        for (int i = 0; i < 1000 && (counter.Reads <= 30 || system.Reads < 3); i++)
        {
            await Task.Delay(5);
        }

        Assert.True(system.Reads >= 3, "the system probe was not read while frames were open");
        Assert.False(probe.GraphicsStopped);

        Assert.True(recorder.ObserveStart(guarded, new ProcessStart(92, guarded.ExeNames[0], Stopwatch.GetTimestamp()), null)); // 막는 게임이 시작함: 이 호출이 돌아온 뒤에는 그래픽을 읽지 않아야 함
        int systemReads = system.Reads;
        int pidsBefore = probe.PidsAfterStop.Count;
        Assert.True(probe.GraphicsStopped); // 초 단위 기록의 그래픽 카운터가 닫힘
        Assert.Equal(1, system.DisposeCount); // 시스템 조회 (그래픽 메모리) 도 닫힘
        int reads = counter.Reads;
        for (int i = 0; i < 1000 && counter.Reads < reads + 40; i++)
        {
            await Task.Delay(5);
        }

        Assert.True(counter.Reads >= reads + 40, "the sampling loop stopped");
        Assert.Equal(systemReads, system.Reads); // 그 뒤 시스템 조회는 한 번도 읽히지 않음
        Assert.Equal(pidsBefore, probe.PidsAfterStop.Count); // 닫힌 뒤에는 게임 번호를 넘기는 그래픽 읽기가 없음

        recorder.EndSession(game.Name);
        recorder.EndSession(guarded.Name);
        Assert.Equal(1, system.DisposeCount); // 끝날 때 다시 닫지 않음
        Assert.True(probe.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterTheGameProcessIsGoneNoRowAndNoOutsideCpuIsAddedWhetherOrNotFramesWereBlocked(bool blocked)
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var probe = new FakeSeries { ObsTicksPerRead = 10_000_000 }; // 읽을 때마다 obs.exe 가 1.0 코어-초
        PlayRecorder recorder = Recorder(dir, log, counter, new FakeFrames(), () => probe, blocker: blocked ? _ => "anti-cheat" : null);
        GameSettings game = Games.Make("Series Game", "Series Game.exe");
        long start = Stopwatch.GetTimestamp();
        Assert.True(recorder.ObserveStart(game, new ProcessStart(34, game.ExeNames[0], start), null));
        for (int i = 0; i < 1000 && counter.Reads <= 100; i++)
        {
            await Task.Delay(5);
        }

        int readsAtGone = probe.Reads;
        recorder.NoteGone(new Dictionary<string, DateTimeOffset> { [game.Name] = DateTimeOffset.UtcNow });
        double goneSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        int target = counter.Reads + 100;
        for (int i = 0; i < 1000 && counter.Reads <= target; i++)
        {
            await Task.Delay(5);
        }

        recorder.EndSession(game.Name);

        long maxT = Lines(Assert.Single(SeriesFiles(dir, ".csv"), f => !f.EndsWith(".lists.csv", StringComparison.Ordinal))).Skip(1).Max(r => long.Parse(r.Split(',')[0], System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(maxT <= (long)Math.Floor(goneSeconds), $"row {maxT} is after the gone second {goneSeconds}"); // 종료 시각 뒤의 초는 줄이 없음
        string line = Assert.Single(log.Lines, l => l.Contains("Series Game: CPU outside the game and the service over this play (core-seconds): obs.exe ", StringComparison.Ordinal));
        double cpu = double.Parse(System.Text.RegularExpressions.Regex.Match(line, @"obs\.exe (\d+\.\d)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(cpu, 10, readsAtGone + 1); // 종료 시각 앞의 표본만 셈
        if (blocked)
        {
            Assert.True(probe.Reads > readsAtGone + 20, "the series probe stopped being read, so the test does not show the cut"); // 막힌 플레이는 유예 중에도 표본을 읽지만 더하지 않음
        }
    }

    [Fact]
    public async Task APausedGameOpensNoSeriesEvenThoughItsFrameTimesAreBlocked()
    {
        using var dir = new TempDir();
        using var counter = new DiskCounter();
        int opened = 0;
        PlayRecorder recorder = Recorder(dir, new ListLog(), counter, new FakeFrames(), () =>
        {
            opened++;
            return new FakeSeries();
        }, blocker: _ => "policy"); // 끄거나 일시 중지한 게임은 추적을 하지 않으므로 프레임 없이도 열지 않음

        _ = await Play(recorder, counter, "Paused Game", 46, paused: true);

        Assert.Equal(0, opened);
        Assert.False(Directory.Exists(dir.Combine("play_series")));
    }

    [Fact]
    public async Task AFailureWhileBuildingSecondsOfAGateBlockedPlayStopsOnlyItsSeriesAndTheRecordIsKept()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var probe = new FakeSeries { BadRaw = true };
        PlayRecorder recorder = Recorder(dir, log, counter, new FakeFrames(), () => probe, blocker: _ => "anti-cheat");

        GameSettings game = await Play(recorder, counter, "Gated Bad", 45);

        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(dir.Combine("play_samples.json")));
        Assert.Equal("complete", json.RootElement.GetProperty("games").GetProperty(game.Name).EnumerateArray().Last().GetProperty("status").GetString());
        Assert.Single(log.Lines, l => l.Contains("play series stopped (NullReferenceException)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ThePlayStartsAsLoadingAtTheExecutableStartTheSecondsLineSaysSoAndTheStateIsForgottenWhenTheSessionEnds()
    {
        using var dir = new TempDir();
        var log = new ListLog();
        using var counter = new DiskCounter();
        var frames = new FakeFrames();
        frames.Seconds.Add(new FrameSecond(0, 100, 62.5, 1, 1));
        PlayRecorder recorder = Recorder(dir, log, counter, frames, () => new FakeSeries());

        GameSettings game = await Play(recorder, counter, "Load Game", 40);

        string second0 = Assert.Single(Lines(Assert.Single(SeriesFiles(dir, ".csv"), f => !f.EndsWith(".lists.csv", StringComparison.Ordinal))), l => l.StartsWith("0,", StringComparison.Ordinal));
        Assert.Equal("loading", Cell(second0, "load_phase")); // 시험은 1 초도 안 돌아 조용한 15 초가 차지 않음
        Assert.Single(log.Lines, l => l.Contains("Load Game: loading phase started (executable started)", StringComparison.Ordinal));
        Assert.Contains(log.Lines, l => l.Contains("Load Game: loading phase ended after", StringComparison.Ordinal) && l.Contains("(play ended)", StringComparison.Ordinal));
        Assert.Equal(LoadState.Unknown, recorder.LoadPhases.StateOf(game.Name));
    }

    [Fact]
    public async Task TheLoadingJudgmentStillRunsWithTheSeriesSwitchedOffOrTheGateBlockingFrameTimesUsingOnlyTheDiskRule()
    {
        using var off = new TempDir();
        var offLog = new ListLog();
        using var offCounter = new DiskCounter();
        PlayRecorder disabled = Recorder(off, offLog, offCounter, new FakeFrames(), () => new FakeSeries(), enabled: () => false);
        _ = await Play(disabled, offCounter, "Off Game", 41);

        using var blocked = new TempDir();
        var blockedLog = new ListLog();
        using var blockedCounter = new DiskCounter();
        var gatedProbe = new FakeSeries();
        PlayRecorder gated = Recorder(blocked, blockedLog, blockedCounter, new FakeFrames(), () => gatedProbe, blocker: _ => "anti-cheat");
        _ = await Play(gated, blockedCounter, "Gated Game", 42);
        Assert.Empty(gatedProbe.Pids);

        Assert.Single(offLog.Lines, l => l.Contains("Off Game: loading phase started (executable started)", StringComparison.Ordinal));
        Assert.Single(blockedLog.Lines, l => l.Contains("Gated Game: loading phase started (executable started)", StringComparison.Ordinal));
        Assert.False(Directory.Exists(off.Combine("play_series"))); // 기록은 없어도 판정은 돎
        Assert.True(Directory.Exists(blocked.Combine("play_series"))); // 게이트에 막힌 게임은 프레임 없이 기록하고, 판정은 디스크 규칙만 씀 (게임의 그래픽 값은 읽지 않음)
    }

    // ---- 가짜 ----

    private sealed class FakeSeries : IPlaySeriesProbe
    {
        private int _reads;

        public bool Throw { get; init; }
        public bool BadRaw { get; init; }
        public bool Disposed { get; private set; }
        public bool GraphicsStopped { get; private set; }
        public PlaySeriesSystemRaw? Wide { get; init; }
        public long ObsTicksPerRead { get; init; } = 1000;
        public int Reads => Volatile.Read(ref _reads);
        public List<int> Pids { get; } = [];
        public List<int> PidsAfterStop { get; } = [];

        public PlaySeriesSystemRaw? ReadWide() => Wide;

        public void StopGraphics() => GraphicsStopped = true;

        // 읽을 때마다 같은 양씩 늘어 (시스템 틱 10000 중 유휴 5000, 게임 2000, 서비스 100, obs.exe 1000, obs.exe 쓰기 4096) 초마다 값이 같음
        public PlaySeriesRaw Read(IReadOnlyCollection<int> gamePids)
        {
            lock (Pids)
            {
                Pids.AddRange(gamePids);
                if (GraphicsStopped)
                {
                    PidsAfterStop.AddRange(gamePids); // 닫힌 뒤에도 게임 번호를 받으면 그래픽 몫을 읽을 수 있음
                }
            }

            if (Throw)
            {
                throw new InvalidOperationException("probe failed");
            }

            long n = Interlocked.Increment(ref _reads);
            if (BadRaw)
            {
                return new PlaySeriesRaw(n, n * 2, null!, Environment.ProcessId, 1, null, null, null, null, string.Empty);
            }

            return new PlaySeriesRaw(n * 5000, n * 10_000,
                [new(0, "Idle", n * 5000, 0), new(34, "Series Game.exe", n * 2000, 0), new(Environment.ProcessId, "testhost.exe", n * 100, 0), new(999, "obs.exe", n * ObsTicksPerRead, n * 4096)],
                Environment.ProcessId, 7000, n * Mib, (uint)(n * 10), 6500, 3000, "keep");
        }

        public MemoryPriorityLists? ReadLists() => new([.. Enumerable.Range(0, 8).Select(i => (100L + i) * Mib)], [.. Enumerable.Range(0, 8).Select(i => (1000L + i) * Mib)], 30 * Mib);

        public void Dispose() => Disposed = true;
    }

    private sealed class WideProbe : IPlaySeriesProbe
    {
        public bool Throw { get; set; }

        public PlaySeriesRaw Read(IReadOnlyCollection<int> gamePids) => new(0, 1000, [], 200, 7000, null, null, null, null, string.Empty);

        public MemoryPriorityLists? ReadLists() => null;

        public PlaySeriesSystemRaw? ReadWide() => Throw ? throw new InvalidOperationException("wide failed") : new PlaySeriesSystemRaw(1, 70, null, null, null, null);

        public void Dispose()
        {
        }
    }

    private sealed class CountingSystem : IPlaySystemProbe
    {
        private int _reads;
        private int _disposed;

        public int Reads => Volatile.Read(ref _reads);
        public int DisposeCount => Volatile.Read(ref _disposed);

        public PlaySystemSample Read()
        {
            _ = Interlocked.Increment(ref _reads);
            return new(12.5, 6128);
        }

        public void Dispose() => _ = Interlocked.Increment(ref _disposed);
    }

    private sealed class FakeSystem : IPlaySystemProbe
    {
        public PlaySystemSample Read() => new(12.5, 6128);

        public void Dispose()
        {
        }
    }

    private sealed class FakeFrames : IFrameSource
    {
        private readonly object _gate = new();
        private readonly TaskCompletionSource<bool> _processAdded = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Action<FakeFrames>? OnStop { get; init; }
        public List<FrameSecond> Seconds { get; } = [];

        public void Stop() => OnStop?.Invoke(this);

        public long AcceptedEvents => 1;
        public long EventsLost => 0;
        public long EventsLate => 0;
        public long EventsOutOfOrder => 0;

        public List<(int Pid, long StartTick)> Added { get; } = [];

        public Task ProcessAdded => _processAdded.Task;

        public List<(int Pid, long EndTick)> Ended { get; } = [];

        public void AddProcess(int pid)
        {
        }

        public void AddProcess(int pid, long startTick)
        {
            lock (_gate)
            {
                Added.Add((pid, startTick));
            }

            _processAdded.TrySetResult(true);
        }

        public void EndProcess(int pid, long endTick)
        {
            lock (_gate)
            {
                Ended.Add((pid, endTick));
            }
        }

        public IReadOnlyList<FrameSecond> TakeSettled(long throughSecond)
        {
            lock (_gate)
            {
                List<FrameSecond> taken = [.. Seconds.Where(s => s.Second <= throughSecond)];
                _ = Seconds.RemoveAll(s => s.Second <= throughSecond);
                return taken;
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeNetwork : INetworkSource
    {
        private readonly object _gate = new();

        public Action<FakeNetwork>? OnStop { get; init; }
        public List<NetworkSecond> Seconds { get; } = [];
        public List<int> Processes { get; } = [];
        public bool Disposed { get; private set; }
        public long AcceptedEvents => 1;
        public long EventsLost => 0;

        public void AddProcess(int pid)
        {
            lock (_gate)
            {
                Processes.Add(pid);
            }
        }

        public void EndProcess(int pid)
        {
        }

        public void Stop() => OnStop?.Invoke(this);

        public IReadOnlyList<NetworkSecond> TakeSettled(long throughSecond)
        {
            lock (_gate)
            {
                List<NetworkSecond> taken = [.. Seconds.Where(s => s.Second <= throughSecond)];
                _ = Seconds.RemoveAll(s => s.Second <= throughSecond);
                return taken;
            }
        }

        public void Dispose() => Disposed = true;
    }

    private sealed class DiskCounter : IPlayDiskCounter
    {
        private readonly object _gate = new();
        private readonly List<(int Threshold, TaskCompletionSource<bool> Signal)> _waiters = [];
        private int _reads;

        public string? PhysicalDisk => "disk1";
        public IReadOnlyList<PlayDiskCounters> Initial { get; } = [new(1, 0, 0, 0, 0, 0)];
        public int Reads => Volatile.Read(ref _reads);

        public Task WaitForReadsGreaterThanAsync(int threshold)
        {
            TaskCompletionSource<bool> signal;
            lock (_gate)
            {
                if (_reads > threshold)
                {
                    return Task.CompletedTask;
                }

                signal = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Add((threshold, signal));
            }

            return signal.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        // 표본마다 읽기 5 건 (0.1 ms), 1024 바이트, 쓰기 3 건 (0.1 ms), 2048 바이트
        public IReadOnlyList<PlayDiskCounters>? Read()
        {
            int reads = Interlocked.Increment(ref _reads);
            TaskCompletionSource<bool>[] ready;
            lock (_gate)
            {
                ready = [.. _waiters.Where(waiter => reads > waiter.Threshold).Select(waiter => waiter.Signal)];
                _waiters.RemoveAll(waiter => reads > waiter.Threshold);
            }

            foreach (TaskCompletionSource<bool> waiter in ready)
            {
                waiter.TrySetResult(true);
            }

            return [new PlayDiskCounters(1, reads * 1024, (uint)(reads * 5), reads * 5_000L, 0, 0, reads * 2048L, (uint)(reads * 3), reads * 3_000L)];
        }

        public void Dispose()
        {
        }
    }
}
