using System.ComponentModel;
using System.Runtime.InteropServices;
using AsterCache.Core;
using AsterCache.Core.Json;
using AsterCache.Core.Logging;
using AsterCache.Core.Prefetch;
using AsterCache.Core.Settings;
using AsterCache.Core.Trace;
using AsterCache.Windows;

namespace AsterCache.Service;

/// C# 서비스가 상주 서비스에 넘길 지시 파일을 만듭니다.
public sealed class ResidentPlanExporter(string dataDir, string configPath, Func<AsterSettings> settings, ILog log,
    Func<(IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete)>? processes = null)
{
    public static readonly TimeSpan StampEvery = TimeSpan.FromMinutes(10);
    private readonly object _gate = new();
    private readonly string _path = Path.Combine(dataDir, "resident_plan.json");
    private readonly string _samplesPath = Path.Combine(dataDir, "play_samples.json");
    private readonly Func<AsterSettings> _settings = settings;
    private readonly ILog _log = log;
    private readonly Func<(IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete)> _processes = processes ?? TakeProcesses;
    private readonly ResidentFileQueries _queries = new();
    private JObject? _document;

    /// 형식 문서 2절: 상주 서비스는 이보다 큰 파일을 읽지 않습니다.
    public const long MaxPlanBytes = 64L << 20;

    private volatile bool _pending; // 전체 새로 만들기를 요청받았지만 아직 게시하지 못함 (게임 실행 중·설정 불일치·공유 위반 등)

    /// 게시하지 못한 전체 새로 만들기가 남아 있는지.
    public bool Pending => _pending;

    /// 서비스 시작·학습 완료·설정 다시 읽기 때 부릅니다. 게시에 성공할 때까지 요청을 기억하고, 못 하는 동안은 기존 내용을 찍기만 합니다.
    public void Rebuild()
    {
        lock (_gate)
        {
            _pending = true;
            AttemptLocked();
        }
    }

    /// 보류된 새로 만들기가 있으면 다시 시도합니다 (등록 게임이 모두 끝난 첫 틱).
    public void RetryPending()
    {
        if (_pending)
        {
            Rebuild();
        }
    }

    /// 10분 표본은 파일 메타데이터·배치·게임 파일 내용을 조회하지 않습니다. 보류된 새로 만들기가 있으면 이 차례에 다시 시도합니다.
    public void Stamp()
    {
        lock (_gate)
        {
            if (_pending)
            {
                AttemptLocked();
                return;
            }

            StampSafeLocked();
        }
    }

    // 못 게시해도 찍기는 이어 갑니다: 설정이 바뀐 뒤라면 상주 서비스가 config_stamp 불일치로 막습니다.
    private void AttemptLocked()
    {
        if (!TryPublishLocked())
        {
            StampSafeLocked();
        }
    }

    private void StampSafeLocked()
    {
        try
        {
            _document ??= ReadCurrent();
            StampLocked();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _log.Warn($"resident plan stamp failed: {e.GetType().Name}");
        }
    }

    // 설정은 디스크에서 다시 읽고, 읽기 전후의 설정 파일 표지가 같고 그 사이 등록 게임이 뜨지 않았을 때만 게시합니다.
    private bool TryPublishLocked()
    {
        try
        {
            _document ??= ReadCurrent();
            ResidentPlanConfigStamp before = ConfigMark(configPath);
            AsterSettings current = _settings();
            if (AnyGameRunning(current.Games))
            {
                return false;
            }

            long generation = ReadGeneration(_document) + 1;
            JObject next = BuildDocument(current, configPath, _samplesPath, generation, DateTimeOffset.UtcNow, _queries, before, () => AnyGameRunning(current.Games));
            if (ConfigMark(configPath) != before)
            {
                _log.Info("resident plan not published: config changed while building");
                return false;
            }

            if (AnyGameRunning(current.Games))
            {
                return false;
            }

            if (!WriteAtomic(_path, next))
            {
                _log.Warn("resident plan not updated: sharing violation");
                return false;
            }

            _document = next;
            _pending = false;
            return true;
        }
        catch (PlanAbortedException)
        {
            _log.Info("resident plan build dropped: a registered game started");
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or SettingsException)
        {
            _log.Warn($"resident plan not updated: {e.GetType().Name}");
            return false;
        }
    }

    /// 설정 파일의 길이와 수정 시각 (파일이 없으면 0, 0).
    public static ResidentPlanConfigStamp ConfigMark(string configPath)
    {
        var fileInfo = new FileInfo(configPath);
        return fileInfo.Exists ? new ResidentPlanConfigStamp(fileInfo.Length, fileInfo.LastWriteTimeUtc.ToFileTimeUtc()) : new ResidentPlanConfigStamp(0, 0);
    }

    /// CLI는 호출자가 지정한 출력 파일에만 씁니다.
    public static JObject BuildDocument(AsterSettings settings, string configPath, string samplesPath, long generation, DateTimeOffset now, ResidentFileQueries? queries = null,
        ResidentPlanConfigStamp? configStamp = null, Func<bool>? gameStarted = null)
    {
        ResidentFileQueries source = queries ?? new ResidentFileQueries();
        source.Abort = gameStarted; // 게임별·파일별 조회를 시작하기 전마다 등록 게임이 떴는지 다시 확인 (떴으면 PlanAbortedException)
        try
        {
            return BuildDocumentCore(settings, samplesPath, generation, now, source, configStamp ?? ConfigMark(configPath), gameStarted);
        }
        finally
        {
            source.Abort = null;
        }
    }

    private static JObject BuildDocumentCore(AsterSettings settings, string samplesPath, long generation, DateTimeOffset now,
        ResidentFileQueries source, ResidentPlanConfigStamp stamp, Func<bool>? gameStarted)
    {
        var games = new List<ResidentPlanGameInput>(settings.Games.Count);
        var cachedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (GameSettings game in settings.Games)
        {
            if (gameStarted?.Invoke() == true)
            {
                throw new PlanAbortedException();
            }

            LoadPhaseSetFile? setFile = LoadPhasePlans.Load(game);
            List<TraceEvent>? rows = setFile is null ? null : LoadPhasePlans.Rows(game);
            var exclusions = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            if (rows is { Count: > 0 })
            {
                HoldFileRules? rules = PrewarmEnv.HoldRules(game, false, static (_, _, _) => null);
                foreach (string path in rows.Select(row => row.Path).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    cachedPaths.Add(path);
                    try
                    {
                        exclusions[path] = rules?.Reason(path) ?? (rules is null ? "hold rules unavailable" : null);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        exclusions[path] = "hold rules unavailable";
                    }
                }
            }

            IReadOnlySet<uint>? disks;
            try
            {
                disks = VolumeDisks.DiskNumbers(game.OriginRoot);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
            {
                disks = null;
            }

            IReadOnlyList<SessionSpan> plays = PlaySessionList.Read(samplesPath, game.Name);
            long? lastPlayEnd = plays.Count == 0 ? null : plays[^1].EndUtc.ToFileTimeUtc();
            string? detected = AutoEnv.DetectAntiCheat(game.OriginRoot);
            games.Add(new ResidentPlanGameInput(
                game.Name,
                game.ExeNames,
                game.Prewarm.TriggerExes,
                LauncherExes.All,
                game.OriginRoot,
                game.AllowedRoots,
                Path.GetPathRoot(game.OriginRoot)?.TrimEnd('\\', '/') ?? string.Empty,
                disks is null ? [] : [.. disks.Order()],
                lastPlayEnd,
                game.AntiCheat,
                detected,
                GamePolicy.AllowsPrewarm(game),
                setFile,
                rows,
                exclusions,
                LoadPhaseRules.CapBlocks(SystemMemory.TotalBytes() / 1048576d) * LoadBoundaries.Block));
        }

        source.Retain(cachedPaths);
        long fileTime = now.UtcDateTime.ToFileTimeUtc();
        var input = new ResidentPlanInput(generation, typeof(Worker).Assembly.GetName().Version?.ToString() ?? "unknown", fileTime, fileTime,
            stamp, games, ViewHold.MinFileBytes);
        return ResidentPlanBuilder.Build(input, source.Info, source.Head, source.Layout);
    }

    public static bool WriteAtomic(string path, JObject document, long maxBytes = MaxPlanBytes)
    {
        string fullPath = Path.GetFullPath(path);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            _ = Directory.CreateDirectory(directory);
        }

        string temp = fullPath + ".tmp";
        DurableFile.WriteAllBytes(temp, FitToLimit(document, maxBytes));
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                File.Move(temp, fullPath, true);
                return true;
            }
            catch (IOException e) when (ShareViolation(e))
            {
                if (attempt == 3)
                {
                    return false;
                }

                Thread.Sleep(100);
            }
        }

        return false;
    }

    /// 들여쓰기 없는 UTF-8 JSON 으로 직렬화하고, maxBytes 를 넘으면 마지막 플레이가 가장 오래된 게임부터 set 을 비워(그 게임의 허락은 모두 false) 한도 안에 들 때까지 줄입니다. 게임 목록은 그대로 둡니다.
    internal static byte[] FitToLimit(JObject document, long maxBytes)
    {
        byte[] bytes = Serialize(document);
        if (bytes.Length <= maxBytes || !document.TryGetValue("games", out object? list) || list is not List<object?> games)
        {
            return bytes;
        }

        foreach (JObject game in games.OfType<JObject>().Where(g => g.TryGetValue("set", out object? set) && set is not null)
            .OrderBy(g => g.TryGetValue("last_play_end_filetime", out object? end) && end is long at ? at : long.MinValue))
        {
            game["set"] = null;
            foreach ((string key, bool reasons) in new[] { ("allow", false), ("allow_reasons", true) })
            {
                if (game.TryGetValue(key, out object? value) && value is JObject map)
                {
                    foreach (string name in map.Select(kv => kv.Key).ToArray())
                    {
                        map[name] = reasons ? "plan size limit" : false;
                    }
                }
            }

            bytes = Serialize(document);
            if (bytes.Length <= maxBytes)
            {
                break;
            }
        }

        return bytes;
    }

    private static byte[] Serialize(JObject document) => PyJson.Utf8.GetBytes(PyJson.Dumps(document, ensureAscii: false, compact: true));

    private void StampLocked()
    {
        _document ??= ReadCurrent();
        if (_document is null)
        {
            return;
        }

        JObject next = ResidentPlanBuilder.Stamp(_document, DateTime.UtcNow.ToFileTimeUtc());
        if (WriteAtomic(_path, next))
        {
            _document = next;
        }
        else
        {
            _log.Warn("resident plan stamp failed: sharing violation");
        }
    }

    private JObject? ReadCurrent()
    {
        try
        {
            return File.Exists(_path) && JsonRead.ReadFile(_path) is JObject document
                && document.TryGetValue("format", out object? format) && format is "astercache-resident-plan"
                && document.TryGetValue("version", out object? version) && version is 1L
                ? document
                : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PyValueException)
        {
            return null;
        }
    }

    private static long ReadGeneration(JObject? document) => document is not null
        && document.TryGetValue("generation", out object? value) && value is long generation && generation > 0 ? generation : 0;

    private static (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete) TakeProcesses()
    {
        IReadOnlyList<(int Pid, string Exe)> list = ProcessSnapshot.TakeChecked(out bool complete);
        return (list, complete);
    }

    private bool AnyGameRunning(IReadOnlyList<GameSettings> games)
    {
        if (games.Count == 0)
        {
            return false;
        }

        try
        {
            return AnyGameRunning(games, _processes());
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return true;
        }
    }

    /// 열거가 불완전하면 떠 있는 게임을 놓칠 수 있어 실행 중으로 봅니다(게임 중 전체 새로 만들기를 막기 위해).
    internal static bool AnyGameRunning(IReadOnlyList<GameSettings> games, (IReadOnlyList<(int Pid, string Exe)> Processes, bool Complete) snapshot)
    {
        if (!snapshot.Complete)
        {
            return true;
        }

        HashSet<string> names = new(snapshot.Processes.Select(p => p.Exe), StringComparer.OrdinalIgnoreCase);
        return games.Any(game => game.ExeNames.Any(names.Contains));
    }

    private static bool ShareViolation(IOException error) => (Marshal.GetHRForException(error) & 0xFFFF) == 32;
}

/// 전체 생성 도중 등록 게임이 떠서 그 생성을 버립니다.
internal sealed class PlanAbortedException : Exception;

/// 한 계획 안에서 같은 파일의 정보·머리·배치를 한 번만 조회합니다.
public sealed class ResidentFileQueries
{
    /// 게임 파일 조회를 시작하기 전마다 부릅니다: 참이면 조회하지 않고 PlanAbortedException.
    internal Func<bool>? Abort { get; set; }

    private sealed record Snapshot(long Length, long MTimeTicks, ResidentPlanFileInfo? Info, byte[]? Head, FileLayoutInfo? Layout);
    private readonly Dictionary<string, Snapshot> _cache = new(StringComparer.OrdinalIgnoreCase);

    public ResidentPlanFileInfo? Info(string path)
    {
        if (Abort?.Invoke() == true)
        {
            throw new PlanAbortedException();
        }

        return Get(path)?.Info;
    }

    public byte[]? Head(string path) => Get(path)?.Head;

    public FileLayoutInfo? Layout(string path) => Get(path)?.Layout;

    internal void Retain(IReadOnlySet<string> paths)
    {
        foreach (string path in _cache.Keys.Where(path => !paths.Contains(path)).ToArray())
        {
            _cache.Remove(path);
        }
    }

    private Snapshot? Get(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
            {
                _cache.Remove(path);
                return null;
            }

            long length = file.Length;
            long ticks = file.LastWriteTimeUtc.Ticks;
            ulong? fileReference = UsnJournal.FileReference(path);
            if (fileReference is { } currentId && _cache.TryGetValue(path, out Snapshot? cached)
                && cached.Length == length && cached.MTimeTicks == ticks && cached.Info?.FileReference == currentId)
            {
                return cached;
            }

            uint attributes = FileGuards.FileAttributes(path);
            byte[]? head = ReadHead(path);
            FileLayoutInfo? layout = FileLayout.Get(path);
            ResidentPlanFileInfo? info = fileReference is { } id
                ? new ResidentPlanFileInfo(id, length, ticks, file.LastWriteTimeUtc.ToFileTimeUtc(), attributes)
                : null;
            Snapshot result = new(length, ticks, info, head, layout);
            if (info is not null && head is { Length: 2 } && layout is { ClusterBytes: > 0, Extents.Count: > 0 })
            {
                _cache[path] = result;
            }

            return result;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException or NotSupportedException)
        {
            _cache.Remove(path);
            return null;
        }
    }

    private static byte[]? ReadHead(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 2, FileOptions.RandomAccess);
        byte[] bytes = new byte[2];
        return stream.Read(bytes, 0, bytes.Length) == bytes.Length ? bytes : null;
    }
}
