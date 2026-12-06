using System.Text;
using AsterCache.Core.Json;

namespace AsterCache.Core.Apply;

/// 실행 기록 (JSON Lines, <see cref="Add"/> 는 줄마다 fsync, <see cref="AddBatched"/> 는 묶어서 fsync). 이어하기와 되돌리기의 힌트일 뿐이고, 진실은 항상 파일의 현재 extent 와 SHA 표본입니다.
/// 줄바꿈은 Windows 텍스트 모드 Python 과 같은 CRLF 입니다. 읽을 때는 LF 도 받습니다.
public sealed class Journal : IDisposable
{
    private bool _fixNewline;
    private readonly List<JObject> _rows = [];
    private readonly object _gate = new(); // 동시 실행의 작업자들이 한 줄씩 차례로 쓰도록 모든 접근을 직렬화
    private FileStream? _file;
    private int _pending;
    private long _lastFlush;

    /// 파일이 있으면 읽습니다. 빈 줄은 무시하고, 마지막 줄만 깨졌으면 (쓰다 멈춤) 버리며, 중간 줄이 깨졌으면 PyValueException.
    public Journal(string path)
    {
        Path = path;
        if (!File.Exists(path))
        {
            return;
        }

        byte[] bytes = File.ReadAllBytes(path);
        string text = new UTF8Encoding(false, true).GetString(bytes);
        List<string> lines = SplitLines(text).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
        for (int i = 0; i < lines.Count; i++)
        {
            try
            {
                _rows.Add(JsonRead.Parse(lines[i]) as JObject ?? throw new PyValueException("journal row is not an object"));
            }
            catch (PyValueException) when (i == lines.Count - 1)
            {
                _fixNewline = true; // 쓰다 멈춘 마지막 줄: 버리고, 다음 쓰기는 새 줄에서 시작
            }
        }

        // 온전한 JSON 이어도 줄바꿈 없이 끝났으면 (쓰기 도중 중단) 다음 줄이 이어 붙지 않도록 다시 씁니다.
        _fixNewline |= bytes.Length > 0 && bytes[^1] != (byte)'\n';
    }

    public string Path { get; }

    /// 묶음 쓰기가 이만큼 쌓이거나 이만큼 시간이 지나면 디스크까지 내립니다.
    public const int BatchRows = 32;

    public static readonly TimeSpan BatchInterval = TimeSpan.FromSeconds(1);

    /// 디스크까지 내린 횟수 (테스트와 진단용).
    public int Flushes { get; private set; }

    /// 시각 원천 (Stopwatch 틱), 테스트가 바꿈.
    public Func<long> Timestamp { get; init; } = System.Diagnostics.Stopwatch.GetTimestamp;

    public IReadOnlyList<JObject> Rows => _rows;

    /// type 이 kind 이고 key 값이 val 인 첫 행. val 은 long/string/null 로 비교합니다.
    public JObject? First(string kind, string key, object? val)
    {
        lock (_gate)
        {
            return _rows.FirstOrDefault(r => r.TryGetValue("type", out object? t) && Equals(t, kind) && r.TryGetValue(key, out object? v) && Equals(v, val));
        }
    }

    /// idx 단계에 마지막으로 기록된 state, 없으면 null.
    public string? LastState(long idx)
    {
        string? state = null;
        lock (_gate)
        {
            foreach (JObject r in _rows)
            {
                if (r.TryGetValue("type", out object? t) && Equals(t, "step") && r.TryGetValue("idx", out object? i) && Equals(i, idx)
                    && r.TryGetValue("state", out object? s))
                {
                    state = s as string;
                }
            }
        }

        return state;
    }

    /// 한 줄 쓰고 디스크까지 내립니다 (앞서 묶어 둔 줄도 함께).
    public void Add(JObject row)
    {
        lock (_gate)
        {
            Write(row);
            Flush();
        }
    }

    /// 한 줄 쓰되 디스크까지는 BatchRows 줄이 쌓이거나 BatchInterval 이 지났을 때만 내립니다. 꼬리가 유실돼도 진실은 파일의 extent 라 이어하기가 다시 정함:
    /// 되돌리기에 필요한 줄 (planned 의 from) 은 이동 전에 <see cref="Flush"/> 로 확정해야 합니다.
    public void AddBatched(JObject row)
    {
        lock (_gate)
        {
            Write(row);
            if (_pending >= BatchRows || Timestamp() - _lastFlush >= BatchInterval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency)
            {
                Flush();
            }
        }
    }

    /// 쓴 줄을 모두 디스크까지 내립니다 (아무것도 안 쌓였으면 아무것도 안 함).
    public void Flush()
    {
        lock (_gate)
        {
            if (_file is null || _pending == 0)
            {
                return;
            }

            _file.Flush(true);
            Flushes++;
            _pending = 0;
            _lastFlush = Timestamp();
        }
    }

    private void Write(JObject row)
    {
        if (_file is null)
        {
            if (_fixNewline)
            {
                // 잘린 조각을 먼저 지움. 아니면 그것이 깨진 중간 줄이 됩니다. 원본은 .bak 로 남기고, 임시 파일을 디스크까지 내린 뒤 이름을 바꿔 교체:
                // 도중에 다시 멈춰도 정상 접두부 (되돌리기의 원래 LCN 기록) 가 사라지지 않습니다.
                File.Copy(Path, Path + ".bak", true);
                string tmp = Path + ".tmp";
                DurableFile.WriteAllBytes(tmp, PyJson.Utf8.GetBytes(string.Concat(_rows.Select(Line))));
                File.Move(tmp, Path, true);
                _fixNewline = false;
            }

            _file = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read);
            _lastFlush = Timestamp();
        }

        byte[] line = PyJson.Utf8.GetBytes(Line(row));
        _file.Write(line);
        _rows.Add(row);
        _pending++;
    }

    public void Close()
    {
        lock (_gate)
        {
            Flush();
            _file?.Dispose();
            _file = null;
        }
    }

    public void Dispose() => Close();

    private static string Line(JObject row) => PyJson.Dumps(row) + "\r\n";

    // str.splitlines 처럼 \r\n, \n, \r 을 모두 줄 끝으로 봅니다 (저널 JSON 은 ensure_ascii 라 다른 구분자가 날것으로 나오지 않음).
    private static IEnumerable<string> SplitLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
}
