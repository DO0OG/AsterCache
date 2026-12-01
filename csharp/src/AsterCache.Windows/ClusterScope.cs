namespace AsterCache.Windows;

/// 한 번의 계획 계산 안에서만 쓰는 임시 보관함: 같은 폴더 (경로 문자열이 같은) 의 볼륨 루트와 같은 볼륨 루트 문자열의 클러스터 바이트 수를 파일마다 다시 묻지 않고 한 번만 묻습니다. 성공한 값만 기억하고, 조회 실패 (null) 는 기억하지 않아 다음 파일에서 수정 전처럼 다시 묻습니다.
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
        _byRoot = _outer?._byRoot ?? new(StringComparer.Ordinal); // 대소문자를 구분하는 폴더에서는 이름만 다른 폴더가 다른 볼륨일 수 있음
        _rootByFolder = _outer?._rootByFolder ?? new(StringComparer.Ordinal);
        _current = this;
    }

    public static ClusterScope Begin() => new();

    internal static ClusterScope? Current => _current;

    /// root 의 값을 query 로 구하고 성공한 값만 기억합니다 (실패 null 이나 던진 query 는 저장하지 않음).
    internal int? Get(string root, Func<int?> query)
    {
        if (_byRoot.TryGetValue(root, out int? value))
        {
            return value;
        }

        value = query();
        if (value is not null)
        {
            _byRoot[root] = value;
        }

        return value;
    }

    /// folder 의 볼륨 루트를 query 로 구하고 성공한 값만 기억합니다 (실패 null 이나 던진 query 는 저장하지 않음).
    internal string? RootOf(string folder, Func<string?> query)
    {
        if (_rootByFolder.TryGetValue(folder, out string? root))
        {
            return root;
        }

        root = query();
        if (root is not null)
        {
            _rootByFolder[folder] = root;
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
        if (ReferenceEquals(_current, this))
        {
            ClusterScope? back = _outer;
            while (back is { _disposed: true })
            {
                back = back._outer; // 바깥이 먼저 닫혔으면 건너뜀: 닫힌 범위를 되살리지 않음
            }

            _current = back;
        }

        if (_outer is null)
        {
            _byRoot.Clear();
            _rootByFolder.Clear();
        }
    }
}
