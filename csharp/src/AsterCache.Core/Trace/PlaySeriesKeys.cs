using System.Globalization;
using System.Text;

namespace AsterCache.Core.Trace;

/// 플레이 기록 파일 이름에 쓰는 게임 키의 규칙. 기록을 쓰는 서비스와 기록을 찾는 학습이 같은 규칙을 씁니다.
/// 새 키는 공백을 밑줄, 밑줄을 두 개로 적어 서로 다른 게임이 같은 키를 갖지 않게 하고, 옛 키 (영숫자·`-`·`.` 밖은 모두 밑줄 한 개) 로 쓴 파일도 찾고 지울 수 있게 남겨 둡니다.
public static class PlaySeriesKeys
{
    /// 게임 이름에서 충돌 없이 파일 이름에 쓸 키. 공백은 밑줄, 밑줄은 두 개로 적습니다.
    public static string Key(string name)
    {
        var key = new StringBuilder(name.Length);
        foreach (char c in name)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '.')
            {
                _ = key.Append(c);
            }
            else if (c == ' ')
            {
                _ = key.Append('_');
            }
            else if (c == '_')
            {
                _ = key.Append("__");
            }
            else
            {
                _ = key.Append('_').Append(((int)c).ToString("X4", CultureInfo.InvariantCulture)).Append('_');
            }
        }

        return key.ToString();
    }

    /// 새 키 규칙 이전에 쓰던 키: 영숫자·`-`·`.` 밖의 글자는 모두 밑줄 한 개.
    public static string LegacyKey(string name) => new(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_').ToArray());

    /// 그 게임의 기록 파일을 찾을 키: 새 키가 먼저, 옛 키는 설정의 다른 게임 키와 겹치지 않을 때만 뒤에 붙습니다.
    /// knownNames 는 설정에 있는 게임 이름 전체입니다. 넘길 수 없는 경로는 null 로 두면 옛 키는 쓰지 않고 새 키만 돌려줍니다 (옛 키 파일이 다른 게임의 것인지 알 수 없으므로 건드리지 않음).
    public static List<string> KeysFor(string gameName, IEnumerable<string>? knownNames)
    {
        string current = Key(gameName);
        string legacy = LegacyKey(gameName);
        if (knownNames is null)
        {
            return [current];
        }

        var keys = new List<string>(2) { current };
        bool legacyShared = !string.Equals(legacy, current, StringComparison.OrdinalIgnoreCase)
            && knownNames.Any(other => !string.Equals(other, gameName, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(Key(other), legacy, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(LegacyKey(other), legacy, StringComparison.OrdinalIgnoreCase))); // 옛 키는 다른 게임의 키와 겹칠 수 있어 그때는 쓰지 않음
        if (!legacyShared && !string.Equals(legacy, current, StringComparison.OrdinalIgnoreCase))
        {
            keys.Add(legacy);
        }

        return keys;
    }
}
