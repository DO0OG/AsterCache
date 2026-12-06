using AsterCache.Core.Logging;
using AsterCache.Core.Settings;

namespace AsterCache.Service;

/// Prewarmer 의 부분 예열 상태: 시작 상한이나 메모리 한도로 핫 범위 목록의 앞부분만 읽은 게임을 기억해, 전체 예열로 오인되지 않게 함.
public sealed partial class Prewarmer
{
    private readonly HashSet<string> _rangeUnknown = new(StringComparer.OrdinalIgnoreCase); // 읽은 범위를 같은 방식으로 다시 만들 수 없는 부분 상태 (메모리로 멈추거나 한도로 마무리해 창이 없음, 옛 형식의 상태 파일), _gate 로 보호
    private readonly Dictionary<string, long> _partialWindowMib = new(StringComparer.OrdinalIgnoreCase); // 목록이 소진된 창 크기를 보관합니다. _gate 로 보호합니다.

    /// 시작 예열이 상한으로 일부만 읽은 게임이 남아 있는가 (재예열 점검이 "표본이 따뜻함" 으로 건너뛰지 않게).
    public bool SupplementPending(string game)
    {
        lock (_gate)
        {
            return _partial.ContainsKey(game);
        }
    }

    // windowMib: 시작 상한으로 목록을 만든 창 (실제 읽은 양보다 크면 목록이 창보다 짧은 것이라 창 크기를 남김).
    private void NotePartial(GameSettings game, long warmedMib, long hotMib, long windowMib)
    {
        lock (_gate)
        {
            if (_memoryPartial.ContainsKey(game.Name))
            {
                return; // 메모리 상한이 더 작게 읽어 이미 실제 읽은 양으로 기록함
            }

            _ = _rangeUnknown.Remove(game.Name);
            if (windowMib > warmedMib && windowMib <= hotMib)
            {
                _partialWindowMib[game.Name] = windowMib;
            }
            else
            {
                _partialWindowMib.Remove(game.Name);
            }

            _partial[game.Name] = (warmedMib, hotMib);
            _resume.Remove(game.Name); // 부분 상태를 새로 정함: 옛 이어 읽기 위치는 낡음
        }

        _log.Info($"{game.Name}: startup prewarm read {warmedMib} of {hotMib} MiB");
    }

    private static long MibBytes(long mib) => mib <= 0 ? 0 : mib > long.MaxValue >> 20 ? long.MaxValue : mib << 20;

    private static string MibText(long bytes) => $"{bytes / 1048576.0:F2} MiB";
}
