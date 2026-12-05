using System.Globalization;
using System.Text;
using AsterCache.Core.Logging;
using AsterCache.Core.Trace;

namespace AsterCache.Service;

/// 게임 디스크의 초별 쓰기·읽기 완료 요약 파일 (`play_series` 폴더의 `<게임 키>_<시작 시각>.diskio.csv`).
/// 플레이 기록과 맞추는 열은 t_s (관찰 시작 뒤 초) 와 at_unix_ms (그 초의 시작, UTC 유닉스 밀리초). 관찰을 시작한 시각은 플레이 시작과 몇 초 어긋날 수 있어 at_unix_ms 로 맞춥니다.
/// observed_ms 는 그 초 가운데 세션이 켜져 있던 길이 (밀리초): 세션을 멈춘 초는 1000 보다 짧고, 멈춘 뒤의 초는 행이 없습니다.
/// obs 열이 0 과 구분합니다: ok = 관찰한 초, lost = 세션이 이벤트를 잃었음 (어느 초인지는 모름), no_disk = 게임의 물리 디스크를 몰라 집계하지 않음, cap = 이 행 번호부터는 행 상한이라 담지 않음.
internal static class PlayDiskIoFile
{
    public const string Suffix = ".diskio.csv";

    public const string Header = "t_s,at_unix_ms,obs,observed_ms,game_write_bytes,service_write_bytes,system_write_bytes,other_write_bytes,unknown_write_bytes,other_top_name,other_top_bytes,"
        + "write_n,write_mean_ms,write_max_ms,game_read_n,game_read_mean_ms,game_read_max_ms,flush_n,stop_reason";

    /// 파일 이름 (게임 키와 시작 시각은 초 단위 기록 파일과 같은 규칙).
    public static string FileName(string gameName, DateTimeOffset startedAt) => $"{PlaySeriesFile.StemFor(gameName, startedAt)}{Suffix}";

    internal static string StagePath(string directory, string playId) => Path.Combine(directory, $".{playId}.diskio.tmp");

    /// 한 번에 써서 (임시 파일 뒤 이동) 같은 게임의 오래된 파일을 지웁니다 (초 단위 기록과 같은 보존 개수). 쓰지 못하면 예외 (호출 쪽이 알림).
    public static void Save(string directory, string gameName, DateTimeOffset startedAt, DiskIoSeriesSnapshot series, ILog log) =>
        SaveForStem(directory, gameName, PlaySeriesFile.StemFor(gameName, startedAt), series, log);

    /// 플레이 기록이 쓰는 파일 줄기 (게임 키와 시작 시각) 를 그대로 받아 같은 이름으로 저장합니다.
    public static void SaveForStem(string directory, string gameName, string stem, DiskIoSeriesSnapshot series, ILog log)
    {
        _ = Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, stem + Suffix);
        string temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, new UTF8Encoding(false).GetBytes(Format(series)));
            File.Move(temp, path, true);
        }
        catch
        {
            try
            {
                File.Delete(temp); // 교체에 실패해도 임시 파일을 남기지 않음 (보존 규칙은 저장에 성공한 파일에만)
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 지우지 못한 임시 파일은 다음 저장이 덮어씀
            }

            throw;
        }

        log.Info($"{gameName}: disk write series: {Path.GetFileName(path)} ({series.Rows.Count} s{(series.Capped ? ", capped" : string.Empty)}{(series.Mapped ? string.Empty : ", game disk unknown")})");
        PlaySeriesFile.PruneDiagnosticFiles(directory, gameName);
    }

    /// 진단 회차의 CSV를 플레이 ID 임시 파일에 기록합니다. 최종 경로 이동과 보존은 AutoTracer 의 단일 게시 경로가 맡습니다.
    internal static string Stage(string directory, string playId, DiskIoSeriesSnapshot series, CancellationToken cancellationToken)
    {
        _ = Directory.CreateDirectory(directory);
        string path = StagePath(directory, playId);
        WriteStage(path, Format(series, cancellationToken), cancellationToken);
        return path;
    }

    public static string Format(DiskIoSeriesSnapshot series)
        => Format(series, default);

    private static string Format(DiskIoSeriesSnapshot series, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder(128 + (series.Rows.Count * 120)).Append(Header).Append('\n');
        long originMs = series.OriginUtc.ToUnixTimeMilliseconds();
        string obs = series.EventsLost > 0 ? "lost" : "ok";
        if (!series.Mapped)
        {
            AppendMarker(sb, 0, originMs, "no_disk", series.StopReason);
        }

        foreach (DiskIoSecond r in series.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            sb.Append(Int(r.T)).Append(',').Append(Int(originMs + (r.T * 1000))).Append(',').Append(obs).Append(',').Append(Int(r.ObservedMs))
                .Append(',').Append(Int(r.GameWriteBytes)).Append(',').Append(Int(r.ServiceWriteBytes)).Append(',').Append(Int(r.SystemWriteBytes))
                .Append(',').Append(Int(r.OtherWriteBytes)).Append(',').Append(Int(r.UnknownWriteBytes))
                .Append(',').Append(Name(r.OtherTopName)).Append(',').Append(r.OtherTopName is null ? string.Empty : Int(r.OtherTopBytes))
                .Append(',').Append(Int(r.WriteCount)).Append(',').Append(Mean(r.WriteLatencySumUs, r.WriteCount)).Append(',').Append(r.WriteCount == 0 ? string.Empty : Ms(r.WriteLatencyMaxUs))
                .Append(',').Append(Int(r.GameReadCount)).Append(',').Append(Mean(r.GameReadLatencySumUs, r.GameReadCount)).Append(',').Append(r.GameReadCount == 0 ? string.Empty : Ms(r.GameReadLatencyMaxUs))
                .Append(',').Append(Int(r.FlushCount)).Append(',').Append(Name(series.StopReason)).Append('\n');
        }

        if (series.Capped)
        {
            AppendMarker(sb, series.Rows.Count, originMs, "cap", series.StopReason);
        }

        return sb.ToString();
    }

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

    // 값 칸을 모두 비운 표지 행 (집계하지 않았거나 담지 않은 구간의 시작)
    private static void AppendMarker(StringBuilder sb, long t, long originMs, string obs, string? stopReason) =>
        sb.Append(Int(t)).Append(',').Append(Int(originMs + (t * 1000))).Append(',').Append(obs).Append(',', 16).Append(Name(stopReason)).Append('\n');

    // 같은 게임 키의 suffix (.diskio.csv, 긴 프레임 파일은 .longframes.csv) 파일 가운데 시작 시각이 가장 늦은 KeepPerGame 개만 남깁니다. 지우지 못해도 다음 플레이에서 다시 시도합니다.
    internal static void Prune(string directory, string gameName, string suffix)
    {
        _ = suffix;
        PlaySeriesFile.PruneDiagnosticFiles(directory, gameName);
    }

    private static string Int(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Ms(long micros) => (micros / 1000d).ToString("F2", CultureInfo.InvariantCulture);

    private static string Mean(long sumMicros, long count) => count == 0 ? string.Empty : Ms((long)Math.Round((double)sumMicros / count));

    // 이름 칸: 쉼표·따옴표·줄바꿈이 줄을 깨지 않게 밑줄로 바꿈 (초 단위 기록의 이름 칸과 같은 규칙)
    private static string Name(string? name) => name is null ? string.Empty : string.Concat(name.Select(c => c is ',' or '"' or '\r' or '\n' ? '_' : c));
}
