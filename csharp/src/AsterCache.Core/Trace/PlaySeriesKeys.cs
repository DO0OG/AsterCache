using System.Globalization;
using System.Text;

namespace AsterCache.Core.Trace;

/// 플레이 기록 파일 이름에 쓰는 게임 키의 규칙. 기록을 쓰는 서비스와 기록을 찾는 학습이 같은 규칙을 씁니다.
/// 새 키는 공백을 밑줄, 밑줄을 두 개로 적어 서로 다른 게임이 같은 키를 갖지 않게 하고, 옛 키 (영숫자·`-`·`.` 밖은 모두 밑줄 한 개) 로 쓴 파일도 찾고 지울 수 있게 남겨 둡니다.
public static class PlaySeriesKeys
{
    private static readonly object KnownGameNamesGate = new();
    private static readonly HashSet<string> KnownGameNames = new(StringComparer.OrdinalIgnoreCase);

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

    /// 설정된 이름을 기억해 옛 키와 새 키가 다른 게임의 파일을 가리키는지 확인합니다.
    public static void AddKnownGameNames(IEnumerable<string> names)
    {
        lock (KnownGameNamesGate)
        {
            foreach (string name in names)
            {
                _ = KnownGameNames.Add(name);
            }
        }
    }

    /// 그 게임의 기록 파일을 찾을 키: 새 키가 먼저, 옛 키는 다른 게임의 키와 겹치지 않을 때만 뒤에 붙습니다.
    public static List<string> KeysFor(string gameName)
    {
        string current = Key(gameName);
        string legacy = LegacyKey(gameName);
        string[] names;
        lock (KnownGameNamesGate)
        {
            names = [.. KnownGameNames, gameName];
        }

        var keys = new List<string>(2) { current };
        bool legacyShared = !string.Equals(legacy, current, StringComparison.OrdinalIgnoreCase)
            && names.Any(other => !string.Equals(other, gameName, StringComparison.OrdinalIgnoreCase)
                && (string.Equals(Key(other), legacy, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(LegacyKey(other), legacy, StringComparison.OrdinalIgnoreCase))); // 옛 키는 다른 게임의 키와 겹칠 수 있어 그때는 쓰지 않음
        if (!legacyShared && !string.Equals(legacy, current, StringComparison.OrdinalIgnoreCase))
        {
            keys.Add(legacy);
        }

        return keys;
    }
}
