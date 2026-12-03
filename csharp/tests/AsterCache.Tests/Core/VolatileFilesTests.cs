using AsterCache.Core.Plan;
using Xunit;

namespace AsterCache.Tests.Core;

/// 게임이 임시 파일에 써서 바꿔 넣는 파일과, 업데이트가 아닌데 플레이 사이에 바뀐 파일을 가변으로 고르는 순수 판정.
public sealed class VolatileFilesTests
{
    private static HashSet<string> Known(params string[] paths) => new(paths, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void AWriteToAKnownFilesPathPlusAShortSuffixPointsAtTheKnownFile()
    {
        HashSet<string> known = Known(@"D:\game\cod26\shadercache\code_post_gfx.psolib", @"D:\game\data.bin");
        string[] written =
        [
            @"D:\game\cod26\shadercache\code_post_gfx.psolib.tmp", // 접미사 4자
            @"D:\game\data.bin~", // 접미사 1자
            @"D:\game\DATA.BIN.new", // 대소문자가 달라도 같은 파일
            @"D:\game\data.bin.0123456789", // 접미사가 8자를 넘음
            @"D:\game\other.log.tmp", // 알려진 파일이 아님
            @"D:\game\data.bin\x", // 폴더 경계를 넘는 꼬리
            @"D:\game\data.bin", // 접미사가 없는 쓰기는 이미 쓰기 표시가 따로 잡음
        ];

        string[] replaced = [.. VolatileFiles.TempReplaced(written, known)];

        Assert.Equal([@"D:\game\cod26\shadercache\code_post_gfx.psolib", @"D:\game\data.bin", @"D:\game\data.bin"], replaced); // 알려진 파일에 저장된 표기
    }

    [Fact]
    public void ABulkChangeWithinTheWindowCountsAsAnUpdateAndTheOthersStayAlone()
    {
        long second = TimeSpan.TicksPerSecond;
        long t0 = 134_000_000_000_000_000;
        (string Path, long MTimeTicks)[] changed =
        [
            ("a", t0), ("b", t0 + (3 * second)), ("c", t0 + (10 * second)), ("d", t0 + (20 * second)), // 20초 안에 4개: 업데이트
            ("shader1", t0 + (600 * second)), ("shader2", t0 + (900 * second)), ("shader3", t0 + (1500 * second)), // 몇 분씩 떨어진 개별 변경
        ];

        string[] alone = [.. VolatileFiles.ChangedAlone(changed)];

        Assert.Equal(["shader1", "shader2", "shader3"], alone);
    }

    [Fact]
    public void FewerThanTheBulkCountAreAllChangedAloneEvenWhenCloseTogether()
    {
        long t0 = 134_000_000_000_000_000;

        string[] alone = [.. VolatileFiles.ChangedAlone([("a", t0), ("b", t0 + 1), ("c", t0 + 2)])];

        Assert.Equal(["a", "b", "c"], alone);
        Assert.Empty(VolatileFiles.ChangedAlone([]));
    }
}
