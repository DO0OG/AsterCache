using AsterCache.Windows;

namespace AsterCache.Service;

/// BackgroundYield 가 쓰고 있어 건드리지 않은 프로세스가 쥔 작업 집합을 로그에 남기는 곳.
/// 값은 틱마다 이미 뜨는 시스템 전체 프로세스 표본 (_usageBuffer) 의 작업 집합이라 프로세스를 새로 열지 않습니다. 번호와 생성 시각이 모두 같은 표본만 그 대상의 값으로 칩니다 (번호를 이어받은 다른 프로세스의 값을 더하지 않음).
/// 이름별로 합친 값의 세션 최댓값을 기억해 세션이 끝날 때 한 줄로 남깁니다 (기억하는 이름은 SparedNamesKept 개까지, 표시는 큰 순서로 SparedNamesShown 개와 나머지 합).
public sealed partial class BackgroundYield
{
    public const int SparedNamesKept = 256; // 세션 동안 기억하는 이름의 상한 (플레이의 다른 프로세스 CPU 줄과 같은 수), 넘는 새 이름은 기억하지 않고 줄에 + 로만 표시
    public const int SparedNamesShown = 5; // 세션 끝 줄에 이름으로 보이는 수

    private readonly Dictionary<string, long> _sparedPeak = new(StringComparer.OrdinalIgnoreCase); // 이름별 (같은 이름의 프로세스를 합친) 작업 집합의 이 세션 최댓값
    private bool _sparedOverflow; // 상한 때문에 기억하지 못한 이름이 있음

    // 쓰고 있어 건드리지 않는 대상 (InheritOnly 가 아니고 쓰고 있는 것으로 판정된) 의 수와 그 작업 집합 합 (바이트), 합에 넣지 못한 수: 표본에 없거나 생성 시각이 다르면 수에는 세고 합에는 더하지 않고 Unread 로 셉니다 (로그가 부분합임을 보이려고).
    private (int Count, long Bytes, int Unread) Spared(IEnumerable<YieldTarget> targets)
    {
        Dictionary<int, ProcessUsage>? sample = null;
        Dictionary<string, long>? byName = null;
        int count = 0;
        int unread = 0;
        long bytes = 0;
        foreach (YieldTarget t in targets)
        {
            if (t.InheritOnly || !_usage.IsInUse(t.Pid, t.Created))
            {
                continue;
            }

            count++;
            if (sample is null)
            {
                sample = new Dictionary<int, ProcessUsage>(_usageBuffer.Count);
                byName = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (ProcessUsage u in _usageBuffer)
                {
                    sample[u.Pid] = u;
                }
            }

            if (t.Created != 0 && sample.TryGetValue(t.Pid, out ProcessUsage found) && found.CreateTime == t.Created)
            {
                bytes += found.WorkingSetBytes;
                byName![t.Exe] = byName.GetValueOrDefault(t.Exe) + found.WorkingSetBytes;
            }
            else
            {
                unread++;
            }
        }

        if (byName is not null)
        {
            NoteSpared(byName);
        }

        return (count, bytes, unread);
    }

    // 로그 괄호 안의 말: 작업 집합 합 (일부만 읽었으면 읽지 못한 수를, 하나도 못 읽었으면 읽지 못함을 적어 0 MiB 로 보이지 않게).
    private static string SparedDetail(int count, long bytes, int unread) =>
        count > 0 && unread == count ? "working set unreadable" : $"{bytes >> 20} MiB working set" + (unread > 0 ? $", {unread} without a reading" : string.Empty);

    private static string SparedText(int count, long bytes, int unread) => $"{count} in-use processes spared ({SparedDetail(count, bytes, unread)})";

    // 이름별 합의 세션 최댓값을 갱신합니다. 기억하는 이름이 상한이면 새 이름은 기억하지 않습니다 (이미 기억한 이름의 최댓값은 계속 갱신).
    private void NoteSpared(Dictionary<string, long> byName)
    {
        foreach ((string name, long bytes) in byName)
        {
            if (_sparedPeak.TryGetValue(name, out long peak))
            {
                _sparedPeak[name] = Math.Max(peak, bytes);
            }
            else if (_sparedPeak.Count < SparedNamesKept)
            {
                _sparedPeak[name] = bytes;
            }
            else
            {
                _sparedOverflow = true;
            }
        }
    }

    /// 세션 끝에 남길 한 줄: 쓰고 있어 건드리지 않은 프로세스를 이름별로 합친 작업 집합의 세션 최댓값이 큰 top 개와 나머지의 이름 수·합 (기억하지 못한 이름이 있었으면 이름 수 뒤에 + 를 붙임). 기억한 것이 없으면 null.
    internal static string? SparedSummary(IReadOnlyDictionary<string, long> peakByName, bool overflow, int top = SparedNamesShown)
    {
        if (peakByName.Count == 0)
        {
            return null;
        }

        List<KeyValuePair<string, long>> ranked = [.. peakByName.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)];
        string head = string.Join(", ", ranked.Take(top).Select(c => $"{c.Key} {c.Value >> 20}"));
        List<KeyValuePair<string, long>> rest = [.. ranked.Skip(top)];
        string tail = rest.Count > 0 || overflow ? $", {rest.Count}{(overflow ? "+" : string.Empty)} other names {rest.Sum(c => c.Value) >> 20}" : string.Empty;
        return $"background yield: in-use processes spared in this session, largest working set seen per name (MiB): {head}{tail}";
    }
}
