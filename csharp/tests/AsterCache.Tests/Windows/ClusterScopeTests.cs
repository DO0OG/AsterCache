using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Windows;

/// 계획 계산 한 번 (ClusterScope) 안에서만 같은 폴더의 볼륨 루트·같은 볼륨의 클러스터 크기를 성공한 값에 한해 한 번만 묻고, 실패는 다시 묻고, 범위가 닫히면 기억이 남지 않습니다.
public sealed class ClusterScopeTests
{
    [Fact]
    public void TheSameRootIsQueriedOnceAndDifferentRootsEachOnceWithCaseSensitiveKeys()
    {
        int calls = 0;
        using ClusterScope scope = ClusterScope.Begin();

        Assert.Equal(4096, scope.Get(@"D:\", () => { calls++; return 4096; }));
        Assert.Equal(4096, scope.Get(@"D:\", () => { calls++; return 1; }));
        Assert.Equal(1, scope.Get(@"d:\", () => { calls++; return 1; })); // 대소문자만 다른 문자열은 다른 열쇠 (대소문자를 구분하는 폴더에서는 다른 볼륨일 수 있음)
        Assert.Equal(512, scope.Get(@"E:\", () => { calls++; return 512; }));

        Assert.Equal(3, calls);
    }

    [Fact]
    public void AFailedQueryIsAskedAgainOnTheNextFileAndOnlyASuccessIsRemembered()
    {
        int calls = 0;
        using ClusterScope scope = ClusterScope.Begin();

        Assert.Null(scope.Get(@"X:\", () => { calls++; return null; }));
        Assert.Equal(4096, scope.Get(@"X:\", () => { calls++; return 4096; })); // 실패 뒤 다시 물어 수정 전처럼 성공
        Assert.Equal(4096, scope.Get(@"X:\", () => { calls++; return 1; })); // 성공한 값은 기억
        Assert.Null(scope.RootOf(@"X:\a", () => { calls++; return null; }));
        Assert.Equal(@"X:\", scope.RootOf(@"X:\a", () => { calls++; return @"X:\"; }));
        Assert.Equal(@"X:\", scope.RootOf(@"X:\a", () => { calls++; return null; }));

        Assert.Equal(4, calls);
    }

    [Fact]
    public void AThrowingQueryIsNotStored()
    {
        using ClusterScope scope = ClusterScope.Begin();

        _ = Assert.Throws<InvalidOperationException>(() => scope.Get(@"D:\", () => throw new InvalidOperationException()));

        Assert.Equal(4096, scope.Get(@"D:\", () => 4096));
    }

    [Fact]
    public void FoldersOfTheSameVolumeShareTheClusterQueryButEachFolderAsksItsRootOnce()
    {
        int rootCalls = 0;
        int clusterCalls = 0;
        using ClusterScope scope = ClusterScope.Begin();

        foreach (string folder in new[] { @"D:\g\a", @"D:\g\b", @"D:\g\a" })
        {
            string? root = scope.RootOf(folder, () => { rootCalls++; return @"D:\"; });
            Assert.Equal(4096, scope.Get(root!, () => { clusterCalls++; return 4096; }));
        }

        Assert.Equal((2, 1), (rootCalls, clusterCalls));
    }

    [Fact]
    public void NothingRemainsAfterTheScopeClosesAndInnerScopesShareTheOuterOne()
    {
        int calls = 0;
        using (ClusterScope outer = ClusterScope.Begin())
        {
            _ = outer.Get(@"D:\", () => { calls++; return 4096; });
            using (ClusterScope inner = ClusterScope.Begin())
            {
                _ = inner.Get(@"D:\", () => { calls++; return 4096; }); // 바깥 범위의 기억을 같이 씀
            }

            Assert.Same(outer, ClusterScope.Current);
            _ = outer.Get(@"D:\", () => { calls++; return 4096; }); // 안쪽이 닫혀도 바깥은 그대로
        }

        Assert.Equal(1, calls);
        Assert.Null(ClusterScope.Current);
        using ClusterScope again = ClusterScope.Begin();
        Assert.Equal(8192, again.Get(@"D:\", () => 8192)); // 닫힌 범위의 값은 남지 않음 (볼륨이 바뀌어도 낡은 값이 없음)
    }

    [Fact]
    public void ClosingOutOfOrderDoesNotBringAClosedScopeBack()
    {
        ClusterScope outer = ClusterScope.Begin();
        ClusterScope inner = ClusterScope.Begin();

        outer.Dispose(); // 바깥을 먼저 닫음
        Assert.Same(inner, ClusterScope.Current);
        inner.Dispose();

        Assert.Null(ClusterScope.Current); // 닫힌 바깥 범위가 다시 현재가 되지 않음
    }

    [Theory]
    [InlineData(0x20u, true)]
    [InlineData(0x10u, true)]
    [InlineData(0x420u, false)] // 파일 자체가 링크
    [InlineData(0xFFFFFFFFu, false)] // 속성을 읽지 못함: 폴더로 대신하지 않고 파일 경로로 직접 물음
    public void OnlyAReadableNonLinkFileMayBeAskedThroughItsFolder(uint attributes, bool plain) =>
        Assert.Equal(plain, FileLayout.IsPlainAttributes(attributes));

    [Fact]
    public void ClosingTwiceIsHarmless()
    {
        ClusterScope scope = ClusterScope.Begin();
        scope.Dispose();
        scope.Dispose();

        Assert.Null(ClusterScope.Current);
    }

    [Fact]
    public void LayoutInsideAScopeGivesTheSameClusterSizeAsOutsideForFilesOfOneFolder()
    {
        string dir = Directory.CreateTempSubdirectory("aster_cluster_scope_").FullName;
        try
        {
            string[] files = [Path.Combine(dir, "a.bin"), Path.Combine(dir, "b.bin")];
            foreach (string file in files)
            {
                File.WriteAllBytes(file, new byte[64 << 10]);
            }

            int? expected = FileLayout.ClusterBytes(files[0]);
            Assert.NotNull(expected);
            using ClusterScope scope = ClusterScope.Begin();
            Assert.Equal(expected, files.Select(f => FileLayout.Get(f)?.ClusterBytes).Distinct().Single());
            Assert.Equal(expected, FileLayout.ClusterBytes(files[1])); // 공개 호출은 범위와 상관없이 그대로 조회
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
