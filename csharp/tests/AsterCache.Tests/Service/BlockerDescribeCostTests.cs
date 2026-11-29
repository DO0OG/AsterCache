using System.Diagnostics;
using AsterCache.Core.Settings;
using AsterCache.Service;
using Xunit;
using Xunit.Abstractions;

namespace AsterCache.Tests.Service;

/// 건너뛴 사유 로그의 "막고 있는 프로세스" 설명이 게임마다 프로세스 스냅샷을 새로 뜨지 않음 (같은 디스크 게임 17개 × 키 17개 = 289번을 설명해도 스냅샷 한 번 값의 몇 배가 아님).
public sealed class BlockerDescribeCostTests(ITestOutputHelper output)
{
    [Fact]
    public void DescribingManyGamesDoesNotTakeASnapshotPerGame()
    {
        GameSettings[] games = [.. Enumerable.Range(0, 17).Select(i => new GameSettings("g" + i, [i == 16 ? "explorer.exe" : $"no-such-{i}.exe"], "x", "y", @"D:\G" + i, [@"D:\G" + i], "GAMES", 60))];
        _ = games.Select(DispatchEnv.DescribeBlockers).ToList(); // 첫 호출의 준비 비용을 뺌

        var single = Stopwatch.StartNew();
        _ = ProcessSnapshot.Take();
        double oneSnapshotMs = Math.Max(single.Elapsed.TotalMilliseconds, 0.5);

        var all = Stopwatch.StartNew();
        for (int key = 0; key < 17; key++)
        {
            _ = games.Select(DispatchEnv.DescribeBlockers).ToList();
        }

        output.WriteLine($"289 descriptions {all.Elapsed.TotalMilliseconds:F0} ms, one snapshot {oneSnapshotMs:F1} ms");
        // 프로세스가 적은 기계에서는 스냅샷 한 번이 매우 짧아 비례 기준만으로는 측정 잡음에 흔들리므로 하한을 둠.
        double limitMs = Math.Max(150, 289 * oneSnapshotMs / 4);
        Assert.True(all.Elapsed.TotalMilliseconds < limitMs, $"289 descriptions took {all.Elapsed.TotalMilliseconds:F0} ms, one snapshot {oneSnapshotMs:F1} ms, limit {limitMs:F0} ms");
    }
}
