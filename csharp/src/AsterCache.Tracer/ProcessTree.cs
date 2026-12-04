using AsterCache.Core.Trace;

namespace AsterCache.Tracer;

/// 대상 실행 파일 이름과 그 자손 프로세스를 따라갑니다. 종료한 pid 는 빠지므로 pid 재사용은 새 시작 이벤트로 다시 판정합니다.
internal sealed class ProcessTree
{
    private const int KernelImageNameLength = 15; // 커널 프로세스 이벤트의 짧은 이미지 이름 길이
    private readonly HashSet<int> _active = [];
    private readonly Dictionary<int, bool>? _known; // pid → 게임 트리 여부: 읽기별 기록의 귀속용이라 그 기록을 켠 수집기에서만 채움 (콜백에서는 한 번의 조회)
    private readonly string[] _exeNames;

    public ProcessTree(IReadOnlyCollection<string> exeNames, bool trackAttribution = false)
    {
        _known = trackAttribution ? [] : null;
        _exeNames = exeNames.Select(FileName).ToArray();
        if (_exeNames.Length == 0 || _exeNames.Any(n => n.Length == 0))
        {
            throw new ArgumentException("exe name required", nameof(exeNames));
        }
    }

    public int ActiveCount => _active.Count;

    public bool IsTarget(int pid) => _active.Contains(pid);

    public ReadProcessAttribution Attribution(int pid) => pid <= 0 || _known is null || !_known.TryGetValue(pid, out bool game)
        ? ReadProcessAttribution.Unknown
        : game ? ReadProcessAttribution.GameTree : ReadProcessAttribution.Other;

    public bool Start(int pid, int parentPid, string image)
    {
        bool target = _active.Contains(parentPid) || Matches(image);
        if (pid > 0 && _known is not null)
        {
            _known[pid] = target;
        }

        if (target)
        {
            _active.Add(pid);
        }
        else
        {
            _active.Remove(pid);
        }

        return target;
    }

    /// 자손이 아니라 등록된 실행 파일 이름 자체의 시작인가.
    public bool IsRegistered(string image) => Matches(image);

    public void Stop(int pid)
    {
        _active.Remove(pid);
        _known?.Remove(pid);
    }

    private bool Matches(string image)
    {
        string name = FileName(image);
        return name.Length > 0 && _exeNames.Any(exe =>
            exe.Equals(name, StringComparison.OrdinalIgnoreCase)
            || (name.Length == KernelImageNameLength && exe.StartsWith(name, StringComparison.OrdinalIgnoreCase)));
    }

    private static string FileName(string path) => path[(path.LastIndexOfAny(['\\', '/']) + 1)..];
}
