namespace AsterCache.Windows;

/// 한 번의 계획 계산 안에서만 쓰는 임시 보관함: 같은 폴더의 볼륨 루트와 같은 볼륨 루트의 클러스터 바이트 수를 파일마다 다시 묻지 않고 한 번만 묻습니다 (조회 실패 null 도 그 범위 안에서는 그대로 돌려줌).
/// 가장 바깥 범위가 닫히면 비워지므로 값이 호출 사이에 남지 않습니다 (볼륨이 다시 포맷·연결돼도 낡은 값을 쓰지 않음). 같은 스레드에서만 보이고, 안쪽 범위는 바깥 보관함을 같이 씁니다.
public sealed class ClusterScope : IDisposable
{
    [ThreadStatic]
    private static ClusterScope? _current;

    private readonly ClusterScope? _outer = _current;
    private readonly Dictionary<string, int?> _byRoot;
    private readonly Dictionary<string, string?> _rootByFolder;
    private bool _disposed;

    private ClusterScope()
    {
        _byRoot = _outer?._byRoot ?? new(StringComparer.OrdinalIgnoreCase);
        _rootByFolder = _outer?._rootByFolder ?? new(StringComparer.OrdinalIgnoreCase);
        _current = this;
    }

    public static ClusterScope Begin() => new();

    internal static ClusterScope? Current => _current;

    /// root 의 값을 한 번만 query 로 구합니다 (query 가 던지면 저장하지 않음).
    internal int? Get(string root, Func<int?> query)
    {
        if (!_byRoot.TryGetValue(root, out int? value))
        {
            _byRoot[root] = value = query();
        }

        return value;
    }

    /// folder 의 볼륨 루트를 한 번만 query 로 구합니다 (조회 실패 null 포함, query 가 던지면 저장하지 않음).
    internal string? RootOf(string folder, Func<string?> query)
    {
        if (!_rootByFolder.TryGetValue(folder, out string? root))
        {
            _rootByFolder[folder] = root = query();
        }

        return root;
    }

    /// 두 번 불러도 안전합니다.
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _current = _outer;
        if (_outer is null)
        {
            _byRoot.Clear();
            _rootByFolder.Clear();
        }
    }
}
