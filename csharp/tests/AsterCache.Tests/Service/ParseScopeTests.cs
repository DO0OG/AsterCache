using System.Runtime.CompilerServices;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Service;
using AsterCache.Tracer;
using Xunit;

namespace AsterCache.Tests.Service;

/// 한 게임의 예산 추정 (ParseScope) 안에서는 같은 입력의 트레이스를 한 번만 풀고, 입력이 바뀌면 새로 풀며, 범위가 닫히면 행을 쥐고 있지 않습니다.
public sealed class ParseScopeTests : IDisposable
{
    private const long Mib = 1L << 20;
    private readonly string _root = Directory.CreateTempSubdirectory("aster_parsescope_").FullName;
    private readonly GameSettings _game;
    private readonly string _a;
    private readonly string _b;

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
        _a = Path.Combine(gameRoot, "a.bin");
        _b = Path.Combine(gameRoot, "b.bin");
        foreach (string file in new[] { _a, _b })
        {
            using var stream = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            stream.SetLength(8 * Mib);
        }

        Write("a");
    }

    public void Dispose() => Directory.Delete(_root, true);

    // 파일 이름만 다른 같은 길이의 트레이스를 쓰고 수정 시각을 정합니다: sameMark 면 앞과 같게 (길이도 같으므로 같은 입력으로 보임), 아니면 새 값.
    private DateTime _mark = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private void Write(string name, bool sameMark = false)
    {
        _ = TraceWriter.Write([[new TraceEvent(name == "a" ? _a : _b, 0, Mib)]], _game.Trace);
        _mark = sameMark ? _mark : _mark.AddMinutes(1);
        File.SetLastWriteTimeUtc(_game.Trace, _mark);
    }

    private string Which(GameSettings? game = null, CancellationToken ct = default) =>
        Path.GetFileName(PrefetchStreamer.LoadRows(game ?? _game, false, ct).Select(r => r.Path).Distinct().Single());

    [Fact]
    public void WithoutAScopeEveryCallReadsTheFileAgain()
    {
        Write("a");
        Assert.Equal("a.bin", Which());

        Write("b");

        Assert.Equal("b.bin", Which());
    }

    [Fact]
    public void InsideAScopeTheSameInputIsParsedOnce()
    {
        Write("a");
        using (ParseScope.Begin())
        {
            Assert.Equal("a.bin", Which());
            Write("b", sameMark: true); // 길이·수정 시각이 같아 같은 입력으로 보임
            Assert.Equal("a.bin", Which()); // 다시 풀지 않음
            using (ParseScope.Begin())
            {
                Assert.Equal("a.bin", Which()); // 안쪽 범위도 바깥 보관함을 같이 씀
            }
        }

        Assert.Equal("b.bin", Which()); // 범위가 닫히면 비워짐
    }

    [Fact]
    public void AFileReplacedInsideTheScopeIsParsedAgain()
    {
        Write("a");
        using ParseScope scope = ParseScope.Begin();
        Assert.Equal("a.bin", Which());

        Write("b"); // 수정 시각이 달라짐

        Assert.Equal("b.bin", Which());
    }

    [Fact]
    public void TwoGamesWithTheSameTraceButDifferentRawTracesDoNotShareRows()
    {
        GameSettings other = _game with { Name = "scoped2", Plan = Path.Combine(_root, "scoped2.plan.json") }; // 원시 트레이스 경로가 이름과 계획 경로로 정해짐
        Write("a");
        string key = PrefetchStreamer.RowsKey(_game, true, true);

        Assert.Equal(key, PrefetchStreamer.RowsKey(_game, true, true));
        Assert.NotEqual(key, PrefetchStreamer.RowsKey(other, true, true)); // 출처 복원 결과를 나눠 쓰지 않음
        Assert.NotEqual(key, PrefetchStreamer.RowsKey(_game, true, false));

        File.WriteAllText(AutoTracer.RawTracePath(_game), "[]"); // 원시 트레이스가 생기거나 바뀌어도 열쇠가 달라짐
        Assert.NotEqual(key, PrefetchStreamer.RowsKey(_game, true, true));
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
    public void TheScopeClosesWhenTheWorkThrowsOrIsCancelled()
    {
        Assert.Throws<OperationCanceledException>(() =>
        {
            using ParseScope scope = ParseScope.Begin();
            Assert.True(ParseScope.Active);
            _ = Which(ct: new CancellationToken(true));
        });
        Assert.False(ParseScope.Active);

        Assert.Throws<InvalidOperationException>(() =>
        {
            using ParseScope scope = ParseScope.Begin();
            _ = ParseScope.Ranges(() => "k", () => throw new InvalidOperationException());
        });
        Assert.False(ParseScope.Active);
    }

    [Fact]
    public void ClosingTheScopeTwiceRestoresTheOuterOneOnly()
    {
        using ParseScope outer = ParseScope.Begin();
        ParseScope inner = ParseScope.Begin();
        inner.Dispose();
        inner.Dispose();
        Assert.True(ParseScope.Active);

        Write("a");
        Assert.Equal("a.bin", Which());
        Write("b", sameMark: true);
        Assert.Equal("a.bin", Which()); // 바깥 범위는 아직 열려 있음
    }

    [Fact]
    public void AClosedScopeHoldsNoRows()
    {
        WeakReference rows = Fill();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(rows.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Fill()
    {
        var kept = new List<TraceEvent> { new("x", 0, 1) };
        using (ParseScope.Begin())
        {
            _ = ParseScope.Ranges(() => "k", () => kept);
        }

        var weak = new WeakReference(kept);
        kept = null!;
        return weak;
    }
}
