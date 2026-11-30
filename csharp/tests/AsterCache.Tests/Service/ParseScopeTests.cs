using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tracer;
using Xunit;

namespace AsterCache.Tests.Service;

/// 예산 추정 한 번 (ParseScope) 안에서는 같은 트레이스를 한 번만 풀고, 범위를 벗어나면 늘 새로 풉니다.
public sealed class ParseScopeTests : IDisposable
{
    private const long Mib = 1L << 20;
    private readonly string _root = Directory.CreateTempSubdirectory("aster_parsescope_").FullName;
    private readonly GameSettings _game;
    private readonly string _file;

    public ParseScopeTests()
    {
        string gameRoot = Path.Combine(_root, "game");
        Directory.CreateDirectory(gameRoot);
        _game = Games.Make("scoped", "scoped.exe") with
        {
            OriginRoot = gameRoot,
            AllowedRoots = [gameRoot],
            Trace = Path.Combine(_root, "scoped.prefetch.json"),
            Plan = Path.Combine(_root, "scoped.plan.json"),
        };
        _file = Path.Combine(gameRoot, "a.bin");
        using var stream = new FileStream(_file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        stream.SetLength(8 * Mib);
        Write(1);
    }

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(long mib) => TraceWriter.Write([[new TraceEvent(_file, 0, mib * Mib)]], _game.Trace);

    private long Bytes() => PrefetchStreamer.LoadRows(_game, false).Sum(r => r.Length);

    [Fact]
    public void WithoutAScopeEveryCallReadsTheFileAgain()
    {
        Assert.Equal(1 * Mib, Bytes());

        Write(2);

        Assert.Equal(2 * Mib, Bytes());
    }

    [Fact]
    public void InsideAScopeTheFileIsReadOnceAndLaterCallsSeeTheSameRows()
    {
        using (ParseScope.Begin())
        {
            Assert.Equal(1 * Mib, Bytes());
            Write(2);
            Assert.Equal(1 * Mib, Bytes()); // 같은 범위 안이라 다시 풀지 않음
            using (ParseScope.Begin())
            {
                Assert.Equal(1 * Mib, Bytes()); // 안쪽 범위도 바깥 보관함을 같이 씀
            }

            Assert.Equal(1 * Mib, Bytes());
        }

        Assert.Equal(2 * Mib, Bytes()); // 바깥 범위가 닫히면 비워짐
    }

    [Fact]
    public void ARowListFromAScopeCanBeChangedWithoutAffectingTheNextCall()
    {
        using ParseScope scope = ParseScope.Begin();
        List<TraceEvent> first = PrefetchStreamer.LoadRows(_game, false);
        int count = first.Count;
        first.Clear();

        Assert.NotEqual(0, count);
        Assert.Equal(count, PrefetchStreamer.LoadRows(_game, false).Count);
    }

    [Fact]
    public void ClosingTheScopeTwiceRestoresTheOuterOneOnly()
    {
        using ParseScope outer = ParseScope.Begin();
        ParseScope inner = ParseScope.Begin();
        inner.Dispose();
        inner.Dispose();
        Assert.Equal(1 * Mib, Bytes());

        Write(2);

        Assert.Equal(1 * Mib, Bytes()); // 바깥 범위는 아직 열려 있음
    }
}
