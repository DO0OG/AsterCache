using System.Buffers.Binary;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Windows;

/// 프로세서별 시간: 조회 결과 풀기, 앞뒤 차이로 구하는 한 초의 값, 이 PC 에서 실제 조회가 되는지 (구조체 크기가 맞는지).
public sealed class ProcessorTimesTests
{
    [Fact]
    public void ParseReadsIdleKernelPlusUserDpcAndInterruptOfEveryProcessor()
    {
        byte[] bytes = new byte[96];
        long[] first = [10, 100, 20, 5, 7];
        long[] second = [1, 2, 3, 4, 5];
        for (int i = 0; i < 5; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * 8), first[i]);
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(48 + (i * 8)), second[i]);
        }

        Assert.Equal([new ProcessorTime(10, 120, 5, 7), new ProcessorTime(1, 5, 4, 5)], ProcessorTimes.Parse(bytes)); // 커널 + 사용자가 흐른 시간
    }

    [Fact]
    public void UsageIsTheBusiestProcessorAndTheDpcAndInterruptShareOfAllProcessorTime()
    {
        ProcessorTime[] before = [new(0, 0, 0, 0), new(0, 0, 0, 0)];
        ProcessorTime[] after = [new(500, 1000, 50, 10), new(900, 1000, 150, 30)];

        ProcessorUsage usage = ProcessorTimes.Usage(before, after)!.Value;

        Assert.Equal((50.0, 10.0, 2.0), (usage.BusiestPct, usage.DpcPct, usage.InterruptPct)); // 첫 프로세서 50%, DPC 200 / 2000, 인터럽트 40 / 2000
    }

    [Fact]
    public void UsageSkipsAProcessorWhoseCountersWentBackAndIsNullWithoutAnyElapsedTimeOrWhenTheProcessorCountChanged()
    {
        ProcessorTime[] before = [new(100, 1000, 10, 10), new(100, 1000, 10, 10)];
        ProcessorTime[] after = [new(600, 2000, 20, 20), new(50, 500, 5, 5)]; // 둘째는 누계가 줄어듦

        ProcessorUsage usage = ProcessorTimes.Usage(before, after)!.Value;

        Assert.Equal((50.0, 1.0, 1.0), (usage.BusiestPct, usage.DpcPct, usage.InterruptPct));
        Assert.Null(ProcessorTimes.Usage(before, before)); // 흐른 시간이 없음
        Assert.Null(ProcessorTimes.Usage(before, after[..1])); // 프로세서 수가 다름
    }

    [Fact]
    public void TheFirstBufferIsSizedByTheActiveProcessorCountOfTheWholeSystemNotByTheProcessAffinity()
    {
        Assert.Equal(16u * 48, ProcessorTimes.BufferBytes(16)); // 선호도로 코어 둘에 묶여도 (Environment.ProcessorCount 가 2) 시스템의 활성 프로세서 수가 16 이면 16 개분
    }

    [Fact]
    public void TheRealQueriesReturnValuesOnThisPc()
    {
        ProcessorTime[]? cores = ProcessorTimes.Query();

        Assert.NotNull(cores);
        Assert.NotEmpty(cores);
        Assert.All(cores, c => Assert.True(c.Busy >= c.Idle && c.Idle >= 0));
        Assert.NotNull(SystemPageReads.QueryPagefileWrites());
    }
}
