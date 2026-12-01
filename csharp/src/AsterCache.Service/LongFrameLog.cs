using System.Diagnostics;
using System.Globalization;
using System.Text;
using AsterCache.Core.Logging;
using AsterCache.Core.Trace;

namespace AsterCache.Service;

/// 긴 프레임 (Present 간격 100 ms 초과) 마다 그 구간에 걸쳐 있던 게임의 디스크 요청을 한 줄씩 모아 플레이 기록 폴더의 `<게임 키>_<시작 시각>.longframes.csv` 로 남깁니다.
/// 디스크 요청은 트레이스 세션이 이미 받는 완료 이벤트에서 (DiskRequestRing), 프레임은 프레임 세션이 이미 받는 Present 이벤트에서 옵니다. 새 세션·공급자·프로세스 접근은 없습니다.
/// 시계: 두 이벤트의 시각은 같은 QPC 틱이라 변환이 없습니다 (프레임은 FrameBuckets 가, 디스크 요청은 KernelCollector 가 이벤트 머리의 틱을 그대로 씀). 그래서 맞춤 오차는 0 으로 두고,
/// 디스크 쪽 틱이 받은 순간의 Stopwatch 틱과 같은 시계가 아니면 (DiskRequestRing.ClockErrorMs) 그 어긋남을 `align_err_ms` 에 적고 줄의 obs 를 clock_off 로 표시합니다.
/// 한계: 이 기록은 게임이 낸 디스크 요청이 프레임 구간과 겹쳤는지만 보입니다. 게임 스레드가 그 요청을 기다렸는지는 알 수 없습니다. 요청이 어떤 파일의 것인지, 파일 끝에 덧붙이는 쓰기인지는 디스크 완료 이벤트에 없어 담지 않습니다.
/// 디스크 기록이 없는 게임 (고리를 못 찾음) 은 줄도 로그도 만들지 않습니다. 플레이가 끝날 때 한 번 저장하고 한 줄 요약을 로그에 남깁니다.
internal sealed class LongFrameLog(string directory, string gameName, DateTimeOffset startedAt, long originTick, DiskRequestRegistry registry, ILog log)
{
    /// 줄 수 상한: 넘는 긴 프레임은 줄 없이 세기만 하고 마지막에 cap 표지 줄을 하나 둡니다.
    public const int MaxRows = 3000;

    /// 정렬 오차가 이만큼 (긴 프레임 길이 100 ms 의 10%) 넘으면 그 사실을 줄에 남깁니다 (밀리초).
    public const double ClockWarnMs = 10;

    public const string Suffix = ".longframes.csv";

    public const string Header = "start_ms,end_ms,len_ms,load_phase,obs,read_n,read_bytes,write_n,write_bytes,read_longest_start_ms,read_longest_end_ms,read_longest_bytes,"
        + "write_longest_start_ms,write_longest_end_ms,write_longest_bytes,prior_write_n,prior_write_longest_ms,align_err_ms";

    private readonly StringBuilder _rows = new();
    private int _rowCount;
    private DiskRequestRing? _ring;
    private int _outsideLoading;
    private int _loading;
    private int _loadUnknown;
    private int _withWrite;
    private int _withRead;
    private int _neither;
    private int _noDisk;
    private int _partial;
    private double _clockErrorMs;
    private bool _closed;

    public static string FileName(string gameName, DateTimeOffset startedAt) => $"{PlaySeriesFile.Key(gameName)}_{PlaySeriesFile.Stamp(startedAt)}{Suffix}";

    /// 확정된 초 하나의 긴 프레임들을 센 뒤 줄로 만듭니다 (프레임 세션의 표본 루프 스레드에서만 부름).
    public void Add(FrameSecond frame, LoadState load)
    {
        if (_closed || frame.LongFrames is not { Count: > 0 } longs || registry.TryGet(gameName) is not { } ring)
        {
            return; // 디스크 기록이 없는 게임에서는 아무것도 만들지 않음
        }

        _ring = ring;
        foreach (LongFrame f in longs)
        {
            AddOne(ring, f, load);
        }
    }

    private void AddOne(DiskRequestRing ring, LongFrame f, LoadState load)
    {
        switch (load)
        {
            case LoadState.Loading:
                _loading++;
                break;
            case LoadState.NotLoading:
                _outsideLoading++;
                break;
            default:
                _loadUnknown++;
                break;
        }

        bool covered = ring.Covers(f.StartTick, f.EndTick);
        LongFrameDisk disk = covered ? ring.Resolve(f.StartTick, f.EndTick, Stopwatch.Frequency) : default;
        double clockMs = ring.ClockErrorMs;
        _clockErrorMs = Math.Max(_clockErrorMs, clockMs);
        string obs = !covered ? "none" : clockMs > ClockWarnMs ? "clock_off" : disk.Partial ? "partial" : "ok";
        if (!covered)
        {
            _noDisk++;
        }
        else
        {
            _partial += disk.Partial ? 1 : 0;
            _withWrite += disk.Writes > 0 ? 1 : 0;
            _withRead += disk.Reads > 0 ? 1 : 0;
            _neither += disk.Writes == 0 && disk.Reads == 0 ? 1 : 0;
        }

        if (_rowCount >= MaxRows)
        {
            return;
        }

        _rowCount++;
        _ = _rows.Append(Ms(f.StartTick)).Append(',').Append(Ms(f.EndTick)).Append(',').Append(Len(f.EndTick - f.StartTick)).Append(',')
            .Append(load switch { LoadState.Loading => "loading", LoadState.NotLoading => "not_loading", _ => string.Empty }).Append(',').Append(obs);
        if (!covered)
        {
            _ = _rows.Append(',', 13).Append(Num(clockMs)).Append('\n');
            return;
        }

        _ = _rows.Append(',').Append(disk.Reads).Append(',').Append(disk.ReadBytes).Append(',').Append(disk.Writes).Append(',').Append(disk.WriteBytes)
            .Append(',').Append(Top(disk.Reads, disk.ReadLongestStart, disk.ReadLongestEnd, disk.ReadLongestBytes))
            .Append(',').Append(Top(disk.Writes, disk.WriteLongestStart, disk.WriteLongestEnd, disk.WriteLongestBytes))
            .Append(',').Append(disk.PriorWrites).Append(',').Append(disk.PriorWrites == 0 ? string.Empty : Len(disk.PriorWriteLongestTicks))
            .Append(',').Append(Num(clockMs)).Append('\n');
    }

    /// 한 번 저장하고 로그 한 줄을 남깁니다 (디스크 기록이 한 번도 없었으면 둘 다 하지 않음). 쓰지 못해도 예외를 내지 않고 알립니다.
    public void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        if (_ring is not { } ring)
        {
            return;
        }

        registry.Remove(gameName, ring);
        int total = _outsideLoading + _loading + _loadUnknown;
        string saved = string.Empty;
        if (_rowCount > 0)
        {
            try
            {
                saved = Save();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.Warn($"{gameName}: long frame disk requests not written ({e.GetType().Name})");
            }
        }

        log.Info($"{gameName}: long frames (over 100 ms): {total} (outside loading {_outsideLoading}, loading {_loading}, load unknown {_loadUnknown}); "
            + $"with a disk record {total - _noDisk}: write overlapped {_withWrite}, read overlapped {_withRead}, neither {_neither}; no disk record {_noDisk}; ring partial {_partial}; "
            + $"disk requests arriving late {ring.LateRequests}; clock alignment error {_clockErrorMs.ToString("F1", CultureInfo.InvariantCulture)} ms{(_clockErrorMs > ClockWarnMs ? " (large against 100 ms)" : string.Empty)}"
            + (saved.Length == 0 ? string.Empty : $"; {_rowCount} rows{(total > _rowCount ? " (capped)" : string.Empty)}: {saved}"));
    }

    // 한 번에 써서 (임시 파일 뒤 이동) 같은 게임의 오래된 파일을 지웁니다 (초 단위 기록과 같은 보존 개수)
    private string Save()
    {
        _ = Directory.CreateDirectory(directory);
        string name = FileName(gameName, startedAt);
        string path = Path.Combine(directory, name);
        string temp = path + ".tmp";
        string text = Header + "\n" + _rows + (_rowCount < _outsideLoading + _loading + _loadUnknown ? ",,,,cap" + new string(',', 13) + "\n" : string.Empty);
        try
        {
            File.WriteAllBytes(temp, new UTF8Encoding(false).GetBytes(text));
            File.Move(temp, path, true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 지우지 못한 임시 파일은 다음 저장이 덮어씀
            }

            throw;
        }

        PlayDiskIoFile.Prune(directory, gameName, Suffix);
        return name;
    }

    private string Ms(long tick) => ((tick - originTick) * 1000d / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    private static string Len(long ticks) => (ticks * 1000d / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    private static string Num(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    // 가장 오래 걸린 요청의 (시작, 끝, 크기) 세 칸: 요청이 없으면 빈 칸
    private string Top(int count, long start, long end, long bytes) =>
        count == 0 ? ",," : $"{Ms(start)},{Ms(end)},{bytes.ToString(CultureInfo.InvariantCulture)}";
}
