using System.Diagnostics;
using System.Globalization;
using System.Text;
using AsterCache.Core.Logging;
using AsterCache.Core.Trace;

namespace AsterCache.Service;

/// 긴 프레임 (Present 간격 100 ms 이상, 상한 없음: 1 초 이상의 멈춤도 포함) 마다 그 구간에 걸쳐 있던 게임의 디스크 요청을 한 줄씩 모아 플레이 기록 폴더의 `<게임 키>_<시작 시각>.longframes.csv` 로 남깁니다.
/// 디스크 요청은 추적 세션이 이미 받는 완료 이벤트에서 (DiskRequestRing), 프레임은 프레임 세션이 이미 받는 Present 이벤트에서 옵니다. 새 세션·공급자·프로세스 접근은 없습니다.
/// 대조를 미룹니다: 디스크 쪽에는 완료 이벤트만 오므로 프레임이 확정되는 순간에는 아직 끝나지 않은 요청을 모릅니다. 그래서 긴 프레임은 끝난 뒤 DeferSeconds 가 지나서야 (또는 플레이가 끝날 때) 대조해 줄로 만듭니다.
/// 줄이 확실하다고 말하려면 그 프레임 끝에서 DeferSeconds 동안 관찰이 이어졌고 (닫히지 않았고) 그 사이 디스크 이벤트가 전달되고 있었어야 합니다. 아니면 obs 를 incomplete 로 표시하고 요약의 "둘 다 없음" 에서 뺍니다. 링 버퍼가 덮어쓴 요청이 해당할 수 있으면 partial 로 같이 뺍니다.
/// 시계: 두 이벤트의 시각은 같은 QPC 틱이라 변환이 없습니다 (프레임은 FrameBuckets 가, 디스크 요청은 KernelCollector 가 이벤트 머리의 틱을 그대로 씀). 그래서 맞춤 오차는 0 으로 두고,
/// 디스크 쪽 틱이 받은 순간의 Stopwatch 틱과 같은 시계가 아니면 (DiskRequestRing.ClockErrorMs) 그 어긋남을 `align_err_ms` 에 적고 줄의 obs 를 clock_off 로 표시합니다. 이 확인은 시계의 종류가 같은지만 가리며, 틱 변환 오차나 두 세션이 시각을 찍는 지점의 몇 ms 이하 차이는 잡지 못합니다.
/// 한계: 이 기록은 게임이 낸 디스크 요청이 프레임 구간과 겹쳤는지만 보입니다. 게임 스레드가 그 요청을 기다렸는지는 알 수 없습니다. 게임이 설치된 물리 디스크의 요청만 셉니다. 요청이 어떤 파일의 것인지, 파일 끝에 덧붙이는 쓰기인지는 지금 세션이 디스크 완료 이벤트를 파일에 잇지 않아 담지 않습니다.
/// 디스크 기록이 없는 게임 (링 버퍼를 못 찾음) 은 줄도 로그도 만들지 않습니다. 플레이가 끝날 때 한 번 저장하고 한 줄 요약을 로그에 남깁니다.
internal sealed class LongFrameLog(string directory, string gameName, DateTimeOffset startedAt, long originTick, DiskRequestRegistry registry, ILog log,
    Func<long>? clock = null, bool enabled = true, string? playId = null)
{
    private static readonly object PendingGate = new();
    private static readonly Dictionary<string, LongFrameLog> PendingDiagnosticLogs = new(StringComparer.OrdinalIgnoreCase);

    /// 줄 수 상한: 넘는 긴 프레임은 줄 없이 세기만 하고 (대조는 계속함) 마지막에 cap 표지 줄을 하나 둡니다.
    public const int MaxRows = 3000;

    /// 정렬 오차가 이만큼 (긴 프레임 길이 100 ms 의 10%) 넘으면 그 사실을 줄에 남깁니다 (밀리초).
    public const double ClockWarnMs = 10;

    /// 긴 프레임이 끝난 뒤 대조를 미루는 시간 (초). 이 드라이브에서 본 가장 긴 게임 디스크 요청은 읽기 1.9초 (w225 의 run27, 디스크 읽기 최장 1,925 ms) 이고 쓰기는 평균 105 ms·최장 약 246 ms 이므로 그 5배 남짓으로 잡습니다.
    /// 이보다 오래 걸린 요청은 줄에 들어가지 못하며, 그 가능성은 줄에 표시되지 않습니다 (본 적 없는 값이라 재지 못함).
    public const double DeferSeconds = 10;

    public const string Suffix = ".longframes.csv";

    internal static string StagePath(string directory, string playId) => Path.Combine(directory, $".{playId}.longframes.tmp");

    internal static void StageUnavailable(string directory, string playId, string? stopReason, CancellationToken cancellationToken = default)
    {
        _ = Directory.CreateDirectory(directory);
        string path = StagePath(directory, playId);
        string marker = ",,,,not_measured" + new string(',', 13) + ",0," + Csv(stopReason) + "\n";
        WriteStage(path, Header + "\n" + marker, cancellationToken);
    }

    internal static bool StagePending(string directory, string playId, DiskRequestRing? ring, CancellationToken cancellationToken, string? stopReason)
    {
        LongFrameLog? frames;
        lock (PendingGate)
        {
            // 꺼내지 않고 조회: 게시 직전에 보류돼도 다시 게시할 때 같은 표를 쓰도록 표는 DiscardPending 이 지울 때까지 남깁니다.
            _ = PendingDiagnosticLogs.TryGetValue(playId, out frames);
        }

        if (frames is null)
        {
            StageUnavailable(directory, playId, stopReason, cancellationToken);
            return false;
        }

        return frames.StageDiagnostic(directory, ring, cancellationToken, stopReason);
    }

    internal static void DiscardPending(string playId)
    {
        lock (PendingGate)
        {
            _ = PendingDiagnosticLogs.Remove(playId);
        }
    }

    public const string Header = "start_ms,end_ms,len_ms,load_phase,obs,read_n,read_bytes,write_n,write_bytes,read_longest_start_ms,read_longest_end_ms,read_longest_bytes,"
        + "write_longest_start_ms,write_longest_end_ms,write_longest_bytes,prior_write_n,prior_write_longest_ms,align_err_ms,confirmed_intervals,stop_reason";

    private readonly Func<long> _clock = clock ?? Stopwatch.GetTimestamp;
    private readonly string _playId = playId ?? gameName;
    private readonly bool _enabled = enabled;
    private readonly StringBuilder _rows = new();
    private readonly Queue<Pending> _pending = new();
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
    private int _incomplete;
    private int _unverifiedNone;
    private double _clockErrorMs;
    private bool _closed;
    private bool _diskReadLogOnly;
    private bool _diagnosticCloseRequested;
    private string _closeMeasureStatus = "not_measured";
    private long _closeConfirmedIntervals;

    private readonly record struct Pending(LongFrame Frame, LoadState Load, DiskRequestRing Ring);

    public static string FileName(string gameName, DateTimeOffset startedAt) => $"{PlaySeriesFile.StemFor(gameName, startedAt)}{Suffix}";

    private static long DeferTicks => (long)(DeferSeconds * Stopwatch.Frequency);

    /// 확정된 초 하나의 긴 프레임들을 쌓고, 대조를 미룰 시간이 지난 것을 줄로 만듭니다 (프레임 세션의 표본 루프 스레드에서만 부름).
    public void Add(FrameSecond frame, LoadState load)
    {
        if (_closed)
        {
            return;
        }

        DiskRequestRing? current = registry.TryGet(_playId) ?? _ring;
        if (current is not null && current.ClosedBefore(originTick))
        {
            current = null;
        }

        if (!_enabled && current?.DiskReadLogOnly != true)
        {
            return;
        }

        if (current is not null && (current.DiskReadLogOnly || frame.LongFrames is { Count: > 0 }))
        {
            _ring = current;
            _diskReadLogOnly |= current.DiskReadLogOnly;
        }

        if (frame.LongFrames is { Count: > 0 } longs)
        {
            if (current is null)
            {
                return; // 디스크 기록이 없는 게임에서는 아무것도 만들지 않음
            }

            foreach (LongFrame f in longs)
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

                _pending.Enqueue(new Pending(f, load, current));
            }
        }

        Drain(final: false);
    }

    // 대조를 미룰 시간이 지난 긴 프레임을 줄로 만듭니다. final 이면 (플레이 끝) 시간이 안 된 것도 지금 있는 것으로 대조하되 불완전으로 표시합니다.
    private void Drain(bool final)
    {
        long now = _clock();
        while (_pending.TryPeek(out Pending p) && (final || now >= p.Frame.EndTick + DeferTicks))
        {
            _ = _pending.Dequeue();
            Resolve(p, early: now < p.Frame.EndTick + DeferTicks);
        }
    }

    private void Resolve(Pending p, bool early)
    {
        LongFrame f = p.Frame;
        DiskRequestRing ring = p.Ring;
        bool covered = ring.Covers(f.StartTick, f.EndTick);
        LongFrameDisk disk = covered ? ring.Resolve(f.StartTick, f.EndTick, Stopwatch.Frequency) : default;
        double clockMs = ring.ClockErrorMs;
        _clockErrorMs = Math.Max(_clockErrorMs, clockMs);
        long checkedUntil = f.EndTick + DeferTicks;
        bool verified = covered && !early && ring.Covers(f.StartTick, checkedUntil) && ring.Watermark >= f.EndTick + (DeferTicks / 2); // 미룬 시간 동안 관찰이 이어졌고 디스크 이벤트가 전달되고 있었음
        string obs = !covered ? "none" : clockMs > ClockWarnMs ? "clock_off" : disk.Partial ? "partial" : !verified ? "incomplete" : "ok";
        if (!covered)
        {
            _noDisk++;
        }
        else
        {
            _partial += disk.Partial ? 1 : 0;
            _incomplete += !verified ? 1 : 0;
            _withWrite += disk.Writes > 0 ? 1 : 0;
            _withRead += disk.Reads > 0 ? 1 : 0;
            if (disk.Writes == 0 && disk.Reads == 0)
            {
                _neither += obs == "ok" ? 1 : 0;
                _unverifiedNone += obs == "ok" ? 0 : 1; // 확인하지 못한 줄은 "둘 다 없음" 이 아님
            }
        }

        if (_rowCount >= MaxRows)
        {
            return;
        }

        _rowCount++;
        _ = _rows.Append(Ms(f.StartTick)).Append(',').Append(Ms(f.EndTick)).Append(',').Append(Len(f.EndTick - f.StartTick)).Append(',')
            .Append(p.Load switch { LoadState.Loading => "loading", LoadState.NotLoading => "not_loading", _ => string.Empty }).Append(',').Append(obs);
        if (!covered)
        {
            _ = _rows.Append(',', 13).Append(Num(clockMs)).Append(",,\n");
            return;
        }

        _ = _rows.Append(',').Append(disk.Reads).Append(',').Append(disk.ReadBytes).Append(',').Append(disk.Writes).Append(',').Append(disk.WriteBytes)
            .Append(',').Append(Top(disk.Reads, disk.ReadLongestStart, disk.ReadLongestEnd, disk.ReadLongestBytes))
            .Append(',').Append(Top(disk.Writes, disk.WriteLongestStart, disk.WriteLongestEnd, disk.WriteLongestBytes))
            .Append(',').Append(disk.PriorWrites).Append(',').Append(disk.PriorWrites == 0 ? string.Empty : Len(disk.PriorWriteLongestTicks))
            .Append(',').Append(Num(clockMs)).Append(",,\n");
    }

    /// 남은 긴 프레임을 대조하고 (시간이 안 된 것은 불완전) 한 번 저장하며 로그 한 줄을 남깁니다 (디스크 기록이 한 번도 없었으면 둘 다 하지 않음). 쓰지 못해도 예외를 내지 않고 알립니다.
    public void Close(string measureStatus = "measured", long confirmedIntervals = 0)
    {
        if (_closed || _diagnosticCloseRequested)
        {
            return;
        }

        DiskRequestRing? current = registry.TryGet(_playId) ?? _ring;
        if (_ring?.Discarded == true)
        {
            current = _ring;
        }

        if (current is { DiskReadLogOnly: true } && !current.ClosedBefore(originTick))
        {
            _ring = current;
            _diskReadLogOnly |= current.DiskReadLogOnly;
        }

        DiskRequestRing? ring = _ring;
        if (_diskReadLogOnly && ring?.Discarded != true)
        {
            _diagnosticCloseRequested = true;
            _closeMeasureStatus = measureStatus;
            _closeConfirmedIntervals = Math.Max(0, confirmedIntervals);
            lock (PendingGate)
            {
                PendingDiagnosticLogs[_playId] = this;
            }

            return;
        }

        Drain(final: true);
        _closed = true;
        if (ring is null && !_diskReadLogOnly)
        {
            return;
        }

        int total = _outsideLoading + _loading + _loadUnknown;
        string saved = string.Empty;
        if (!_diskReadLogOnly || ring?.Discarded != true)
        {
            if (_diskReadLogOnly || _enabled && _rowCount > 0)
            {
                try
                {
                    saved = Save(measureStatus, confirmedIntervals, ring?.StopReason ?? (measureStatus == "measured" ? "play ended" : measureStatus));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    log.Warn($"{gameName}: long frame disk requests not written ({e.GetType().Name})");
                }
            }
        }

        log.Info($"{gameName}: long frames (100 ms or more): {total} (outside loading {_outsideLoading}, loading {_loading}, load unknown {_loadUnknown}); "
            + $"with a disk record {total - _noDisk}: write overlapped {_withWrite}, read overlapped {_withRead}, neither {_neither} (verified), unverified without overlap {_unverifiedNone} (incomplete {_incomplete}, ring partial {_partial}); no disk record {_noDisk}; "
            + $"disk requests arriving late {ring?.LateRequests ?? 0}; clock alignment error {_clockErrorMs.ToString("F1", CultureInfo.InvariantCulture)} ms{(_clockErrorMs > ClockWarnMs ? " (large against 100 ms)" : string.Empty)}"
            + (saved.Length == 0 ? string.Empty : $"; {_rowCount} rows{(total > _rowCount ? " (capped)" : string.Empty)}: {saved}"));
    }

    // 한 번에 써서 (임시 파일 뒤 이동) 같은 게임의 오래된 파일을 지웁니다 (초 단위 기록과 같은 보존 개수)
    private bool StageDiagnostic(string targetDirectory, DiskRequestRing? ring, CancellationToken cancellationToken, string? stopReason)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _ring = ring ?? _ring;
        if (_ring?.Discarded == true)
        {
            return false;
        }

        Drain(final: true);
        _closed = true;
        string actualStopReason = _ring?.StopReason ?? stopReason ?? _closeMeasureStatus;
        _ = Directory.CreateDirectory(targetDirectory);
        string path = StagePath(targetDirectory, _playId);
        WriteStage(path, Contents(_closeMeasureStatus, _closeConfirmedIntervals, actualStopReason, includeSummary: true), cancellationToken);
        int total = _outsideLoading + _loading + _loadUnknown;
        log.Info($"{gameName}: long frames (100 ms or more): {total} (outside loading {_outsideLoading}, loading {_loading}, load unknown {_loadUnknown}); "
            + $"with a disk record {total - _noDisk}: write overlapped {_withWrite}, read overlapped {_withRead}, neither {_neither} (verified), unverified without overlap {_unverifiedNone} (incomplete {_incomplete}, ring partial {_partial}); no disk record {_noDisk}; "
            + $"disk requests arriving late {_ring?.LateRequests ?? 0}; clock alignment error {_clockErrorMs.ToString("F1", CultureInfo.InvariantCulture)} ms; {_rowCount} rows: {Path.GetFileName(path)}");
        return true;
    }

    private string Contents(string measureMarker, long confirmedIntervals, string? stopReason, bool includeSummary) => Header + "\n" + _rows
        + (_rowCount < _outsideLoading + _loading + _loadUnknown ? ",,,,cap" + new string(',', 15) + "\n" : string.Empty)
        + (includeSummary
            ? ",,,," + measureMarker + new string(',', 13) + "," + Math.Max(0, confirmedIntervals).ToString(CultureInfo.InvariantCulture) + "," + Csv(stopReason) + "\n"
            : string.Empty);

    private static void WriteStage(string path, string text, CancellationToken cancellationToken)
    {
        string temp = path + ".tmp";
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
            {
                for (int offset = 0; offset < bytes.Length; offset += 64 * 1024)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = Math.Min(64 * 1024, bytes.Length - offset);
                    stream.Write(bytes, offset, count);
                }

                cancellationToken.ThrowIfCancellationRequested();
                stream.Flush(flushToDisk: true);
                cancellationToken.ThrowIfCancellationRequested();
            }

            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 취소된 임시 파일은 다음 정리에서 제거합니다.
            }

            throw;
        }
    }

    private string Save(string measureMarker, long confirmedIntervals, string? stopReason)
    {
        _ = Directory.CreateDirectory(directory);
        string name = FileName(gameName, startedAt);
        string path = _diskReadLogOnly ? StagePath(directory, _playId) : Path.Combine(directory, name);
        string temp = path + ".tmp";
        string text = Contents(measureMarker, confirmedIntervals, stopReason, includeSummary: false);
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

        if (!_diskReadLogOnly)
        {
            PlaySeriesFile.PruneDiagnosticFiles(directory, gameName);
        }

        return _diskReadLogOnly ? Path.GetFileName(path) : name;
    }

    private string Ms(long tick) => ((tick - originTick) * 1000d / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    private static string Len(long ticks) => (ticks * 1000d / Stopwatch.Frequency).ToString("F1", CultureInfo.InvariantCulture);

    private static string Num(double value) => value.ToString("F1", CultureInfo.InvariantCulture);

    private static string Csv(string? value) => value is null ? string.Empty : string.Concat(value.Select(c => c is ',' or '"' or '\r' or '\n' ? '_' : c));

    // 가장 오래 걸린 요청의 (시작, 끝, 크기) 세 칸: 요청이 없으면 빈 칸
    private string Top(int count, long start, long end, long bytes) =>
        count == 0 ? ",," : $"{Ms(start)},{Ms(end)},{bytes.ToString(CultureInfo.InvariantCulture)}";
}
