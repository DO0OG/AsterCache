using System.Security.Cryptography;
using System.Text;
using AsterCache.Core.Json;
using AsterCache.Core.Model;
using AsterCache.Core.Trace;

namespace AsterCache.Core.Plan;

public sealed record PlanZone(long? StartLcn, long Clusters);

/// 계획 시점의 파일 지문 [size, mtime_ns]. MOVE_FILE 은 둘 다 바꾸지 않으므로 계획 뒤 다시 쓴 파일을 알아챕니다.
public sealed record Fingerprint(string Path, long Size, long MtimeNs)
{
    /// 1970-01-01 UTC 의 .NET Ticks (MtimeNs 를 시각으로 되돌릴 때).
    public const long UnixEpochTicks = 621355968000000000L;
}

/// plan.json 한 벌. 키 순서와 바이트 표기는 Python 과 같습니다 (<see cref="Dumps"/>, <see cref="Save"/>).
/// Python 과 다른 점: block 과 지문 값 ([size, mtime_ns] 정수 둘) 도 읽을 때 검사하고, 알려진 키 밖의 키는 버립니다.
public sealed record PlanFile(
    long Version, string OriginRoot, string Volume, long ClusterBytes, long Block, PlanZone Zone,
    IReadOnlyList<PlanTask> Tasks, IReadOnlyList<PlanRange> Order, IReadOnlyList<Fingerprint> Fingerprints, JObject Stats)
{
    public const long CurrentVersion = 1;

    /// 희소 파일의 계획 시점 논리 할당 구간. LCN 은 저장하지 않아 정상 이동은 변경으로 보지 않습니다.
    public IReadOnlyDictionary<string, IReadOnlyList<AllocatedRange>> SparseAllocations { get; init; } = new Dictionary<string, IReadOnlyList<AllocatedRange>>(StringComparer.Ordinal);

    public static PlanFile Make(IReadOnlyList<IReadOnlyList<TraceEvent>> sessions, string originRoot, long zoneBytes, long clusterBytes,
        Func<string, IReadOnlyList<Extent>?> extentsFn, Func<string, long>? sizeFn = null, Func<string, Fingerprint>? fingerprintFn = null,
        long? zoneStartLcn = null, long block = HotSet.Block, int minSessions = 1, long preserveBytes = 0, long alignClusters = 4, long fixedClusters = 0,
        Func<string, bool>? sparseFn = null, long capacityBytes = 0, Func<string, bool>? unmovableFn = null, long maxFileBytes = long.MaxValue,
        long largePieceMinBytes = WholeFileLayout.LargePieceMinBytes)
    {
        sizeFn ??= p => new FileInfo(p).Length;
        fingerprintFn ??= FingerprintOf;
        (List<BlockKey> hot, _) = HotSet.Select(sessions, zoneBytes, block, minSessions: minSessions);
        List<Unit> units = Consensus.Order(sessions, hot, block);
        var paths = units.Select(u => u.Path).Distinct(StringComparer.Ordinal).ToList();
        paths.Sort(CodePointComparer.Instance);
        var ext = paths.ToDictionary(p => p, extentsFn, StringComparer.Ordinal);
        var sizes = paths.ToDictionary(p => p, sizeFn, StringComparer.Ordinal);
        var sparsePaths = new HashSet<string>(paths.Where(p => sparseFn?.Invoke(p) == true), StringComparer.Ordinal);
        long zc = zoneBytes / clusterBytes;
        IReadOnlyList<FileDecision>? decisions = null;
        IReadOnlyDictionary<string, long>? offsets = null;
        IReadOnlyDictionary<(string Path, long Vcn), long>? pieceOffsets = null;
        AllocResult alloc;
        if (capacityBytes > 0)
        {
            // 파일 단위 배치: zone.clusters 는 핫 예산 기준 길이 그대로 두고, 파일 단위 배치 파일이 쓸 수 있는 길이만 capacityBytes 로 따로 받음 (예열 예산이 함께 늘지 않게)
            (List<PlanRange> hotOrder, int skippedFiles) = ZoneAllocator.HotRanges(units, ext, clusterBytes, block, sizes, sparsePaths);
            List<FileDecision> classified = WholeFileLayout.Classify(hotOrder, sizes, clusterBytes, capacityBytes / clusterBytes,
                p => WholeFileLayout.InPlaceReason(p, ext[p], sizes[p], clusterBytes, sparsePaths.Contains(p), unmovableFn), maxFileBytes, largePieceMinBytes: largePieceMinBytes, sparse: sparsePaths.Contains);
            WholePlan whole = WholeFileLayout.Allocate(hotOrder, classified, ext, zoneStartLcn, clusterBytes, fixedClusters, sparsePaths, skippedFiles, alignClusters);
            (alloc, decisions, offsets, pieceOffsets) = (whole.Alloc, whole.Decisions, whole.Offsets, whole.PieceOffsets);
        }
        else
        {
            alloc = ZoneAllocator.Allocate(units, ext, zoneStartLcn, zc, clusterBytes, block, sizes, preserveBytes, alignClusters, fixedClusters, sparsePaths);
        }

        // 제자리·재배치 영역 가득·보존으로 조각이 제외되어 지원하지 못하는 작업 (16클러스터 경계 밖) 이 생기는 스파스 파일은 그 파일만 대상에서 빼고 다시 배정합니다 (뺀 파일은 skipped_files 에 셈).
        var unsupported = new HashSet<string>(StringComparer.Ordinal);
        while (decisions is null && sparsePaths.Count > 0)
        {
            var bad = alloc.Tasks.Where(t => sparsePaths.Contains(t.Path) && !SparseAllocation.SupportsMove(t.Vcn, t.Clusters, (sizes[t.Path] + clusterBytes - 1) / clusterBytes))
                .Select(t => t.Path).ToHashSet(StringComparer.Ordinal);
            if (bad.Count == 0)
            {
                break;
            }

            unsupported.UnionWith(bad);
            alloc = ZoneAllocator.Allocate(units.Where(u => !unsupported.Contains(u.Path)).ToList(), ext, zoneStartLcn, zc, clusterBytes, block, sizes, preserveBytes, alignClusters, fixedClusters, sparsePaths);
        }

        JObject stats = alloc.Stats.ToJson();
        if (decisions is not null)
        {
            WholeFileLayout.AddStats(stats, decisions, offsets, pieceOffsets);
        }

        stats.Add("hot_blocks", (long)hot.Count);
        stats.Add("units", (long)units.Count);
        if (sparsePaths.Count > 0)
        {
            stats.Add("supported_hot_blocks", CountOrderedBlocks(alloc.Order, clusterBytes, block)); // 스파스 파일이 있으면 계획이 실제로 지원하는 구간 기준 값
            stats.Add("supported_units", CountSupportedUnits(units, alloc.Order, clusterBytes, block));
            if (unsupported.Count > 0)
            {
                stats.Add("unsupported_sparse_files", (long)unsupported.Count); // 물리 조각이 16클러스터 경계에 맞지 않아 통째로 뺀 스파스 파일 수 (실제 게임에서 많은지 로그로 확인)
            }
        }

        var orderPaths = alloc.Order.Select(o => o.Path).Distinct(StringComparer.Ordinal).ToList();
        orderPaths.Sort(CodePointComparer.Instance);
        var sparseAllocations = orderPaths.Where(sparsePaths.Contains)
            .ToDictionary(p => p, p => SparseAllocation.Normalize(ext[p]!), StringComparer.Ordinal);
        return new PlanFile(CurrentVersion, originRoot, SplitDrive(originRoot).ToUpperInvariant(), clusterBytes, block,
            new PlanZone(zoneStartLcn, zc), alloc.Tasks, alloc.Order, orderPaths.Select(fingerprintFn).ToList(), stats)
        {
            SparseAllocations = sparseAllocations,
        };
    }

    private static long CountOrderedBlocks(IReadOnlyList<PlanRange> order, long clusterBytes, long block)
    {
        var ranges = order.GroupBy(o => o.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(o => (Start: o.Vcn * clusterBytes / block, End: (o.Vcn * clusterBytes + o.Clusters * clusterBytes + block - 1) / block))
                .OrderBy(r => r.Start).ThenBy(r => r.End).ToList(), StringComparer.Ordinal);
        long count = 0;
        foreach (List<(long Start, long End)> list in ranges.Values)
        {
            long start = -1, end = -1;
            foreach ((long nextStart, long nextEnd) in list)
            {
                if (start >= 0 && nextStart <= end)
                {
                    end = Math.Max(end, nextEnd);
                }
                else
                {
                    count += end - start;
                    (start, end) = (nextStart, nextEnd);
                }
            }

            count += end - start;
        }

        return count;
    }

    private static long CountSupportedUnits(IReadOnlyList<Unit> units, IReadOnlyList<PlanRange> order, long clusterBytes, long block)
    {
        var ranges = order.GroupBy(o => o.Path, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(o => (Start: o.Vcn * clusterBytes / block, End: (o.Vcn * clusterBytes + o.Clusters * clusterBytes + block - 1) / block))
                .OrderBy(r => r.Start).ToList(), StringComparer.Ordinal);
        long count = 0;
        foreach (Unit u in units)
        {
            if (!ranges.TryGetValue(u.Path, out List<(long Start, long End)>? supported))
            {
                continue;
            }

            long end = u.Start + u.Count;
            int lo = 0, hi = supported.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (supported[mid].End <= u.Start)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid;
                }
            }

            if (lo < supported.Count && supported[lo].Start < end)
            {
                count++;
            }
        }

        return count;
    }

    /// size 와 mtime_ns. Windows 의 Python st_mtime_ns 는 FILETIME x 100 이라 Ticks 로 정확히 같습니다. 심볼릭 링크 (SSD 보조 저장) 는 대상의 값을 봅니다.
    public static Fingerprint FingerprintOf(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is not null && info.ResolveLinkTarget(true) is FileInfo target)
        {
            info = target;
        }

        return new Fingerprint(path, info.Length, (info.LastWriteTimeUtc.Ticks - Fingerprint.UnixEpochTicks) * 100);
    }

    /// ntpath.splitdrive 의 드라이브 부분 ("D:" 또는 "\\host\share", 없으면 빈 문자열).
    public static string SplitDrive(string p)
    {
        string n = p.Replace('/', '\\');
        if (n.StartsWith(@"\\", StringComparison.Ordinal) && (n.Length < 3 || n[2] != '\\'))
        {
            int i = n.IndexOf('\\', 2);
            if (i == -1)
            {
                return string.Empty;
            }

            int j = n.IndexOf('\\', i + 1);
            if (j == -1)
            {
                j = p.Length;
            }

            return j == i + 1 ? string.Empty : p[..j];
        }

        return n.Length >= 2 && n[1] == ':' ? p[..2] : string.Empty;
    }

    public JObject ToJson()
    {
        var fingerprints = new JObject();
        foreach (Fingerprint f in Fingerprints)
        {
            fingerprints.Add(f.Path, new List<object?> { f.Size, f.MtimeNs });
        }

        var result = new JObject
        {
            { "version", Version },
            { "origin_root", OriginRoot },
            { "volume", Volume },
            { "cluster_bytes", ClusterBytes },
            { "block", Block },
            { "zone", new JObject { { "start_lcn", Zone.StartLcn }, { "clusters", Zone.Clusters } } },
            { "tasks", Tasks.Select(t => t.ToJson()).ToList() },
            { "order", Order.Select(o => o.ToJson()).ToList() },
            { "fingerprints", fingerprints },
            { "stats", Stats },
        };
        if (SparseAllocations.Count > 0)
        {
            result.Add("sparse_allocations", SparseAllocationJson(SparseAllocations));
        }

        return result;
    }

    /// json.dumps(plan, indent=1): LF 줄바꿈, 끝 줄바꿈 없음.
    public string Dumps() => PyJson.Dumps(ToJson(), indent: 1);

    /// Path.write_text(json.dumps(plan, indent=1)) 와 같은 바이트: UTF-8, BOM 없음, Windows 텍스트 모드라 CRLF.
    public void Save(string path)
    {
        // 임시 파일을 디스크까지 내린 뒤 이름을 바꿈: 도중에 멈춰도 잘린 계획이 원본을 덮어쓰지 않음
        string tmp = path + ".tmp";
        DurableFile.WriteAllBytes(tmp, PyJson.Utf8.GetBytes(PyJson.ToCrlf(Dumps())));
        File.Move(tmp, path, true);
    }

    public static PlanFile Load(string path) => FromJson(JsonRead.ReadFile(path));

    /// 계획 지문 (journal header 의 plan_sha): origin_root, cluster_bytes, tasks, order 만 키 정렬 json.dumps 한 SHA-256, 소문자 hex.
    /// 잔여 재계획의 세대 표지 (stats.residual_gen) 가 있는 계획만 그 값도 더함: 같은 task·order 로 다시 계획해도 이전 계획과 SHA 가 달라 저널 교체 (검증 후 보관) 를 거침.
    public string Sha()
    {
        var keep = new JObject
        {
            { "origin_root", OriginRoot },
            { "cluster_bytes", ClusterBytes },
            { "tasks", Tasks.Select(t => t.ToJson()).ToList() },
            { "order", Order.Select(o => o.ToJson()).ToList() },
        };
        if (SparseAllocations.Count > 0)
        {
            keep.Add("sparse_allocations", SparseAllocationJson(SparseAllocations));
        }
        if (Stats.TryGetValue(ResidualPlanner.GenerationKey, out object? gen) && gen is long)
        {
            keep.Add(ResidualPlanner.GenerationKey, gen);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(PyJson.Dumps(keep, sortKeys: true))));
    }

    /// zone 이 실제로 차지하는 길이 (클러스터): 파일 단위 배치 계획은 zone.clusters (핫 예산 기준) 보다 길 수 있어 zone_used_clusters 와 큰 쪽, 범위 계획은 zone.clusters 그대로. 진단·표시용.
    public long ZoneLength => Stats.ContainsKey(WholeFileLayout.RuleKey) && Stats.TryGetValue("zone_used_clusters", out object? used) && used is long u ? Math.Max(Zone.Clusters, u) : Zone.Clusters;

    /// 잔여 재계획이 만든 계획인가 (ResidualPlanner 가 stats.residual = 1 을 적음): 이때 Zone 은 새로 옮길 구간뿐 (전부 제자리면 길이 0) 이고 핫셋은 task 전체입니다.
    public bool IsResidual => Stats.TryGetValue("residual", out object? r) && r is 1L;

    /// 재배치 영역 시작이 아직 없으면 baseLcn 으로 정하고 목표를 그만큼 옮긴 계획. 이미 있으면 같은 객체.
    public PlanFile Resolve(long baseLcn) => Zone.StartLcn is not null
        ? this
        : this with
        {
            Zone = Zone with { StartLcn = baseLcn },
            Tasks = Tasks.Select(t => t with { TargetLcn = t.TargetLcn + baseLcn }).ToList(),
        };

    /// 계획의 핫 범위를 재배치 영역 (= 접근) 순서로 그대로 읽는 선읽기 입력. 크기 합은 stats.hot_bytes.
    public List<TraceEvent> PrefetchTrace(IReadOnlyList<IReadOnlyList<TraceEvent>> sessions)
    {
        var cost = new Dictionary<BlockKey, double>();
        var observedRanges = new Dictionary<string, List<(long Start, long End)>>(StringComparer.OrdinalIgnoreCase);
        foreach (IReadOnlyList<TraceEvent> s in sessions)
        {
            foreach (TraceEvent e in s.Where(e => e.Observed && e.Length > 0))
            {
                if (!observedRanges.TryGetValue(e.Path, out List<(long Start, long End)>? ranges))
                {
                    observedRanges[e.Path] = ranges = [];
                }

                ranges.Add((e.Offset, e.Offset + e.Length));
            }

            foreach (BlockEvent e in TraceEvents.Validated(s, Block))
            {
                for (long b = e.First; b <= e.Last; b++)
                {
                    var key = new BlockKey(e.Path, b);
                    cost[key] = Math.Max(cost.GetValueOrDefault(key, 0.0), e.Cost);
                }
            }
        }

        foreach (string path in observedRanges.Keys.ToList())
        {
            List<(long Start, long End)> ranges = observedRanges[path];
            ranges.Sort((a, b) => a.Start.CompareTo(b.Start));
            var merged = new List<(long Start, long End)>();
            foreach ((long start, long rangeEnd) in ranges)
            {
                if (merged.Count > 0 && start <= merged[^1].End)
                {
                    merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, rangeEnd));
                }
                else
                {
                    merged.Add((start, rangeEnd));
                }
            }

            observedRanges[path] = merged;
        }

        var rows = new List<TraceEvent>(Order.Count);
        for (int rangeGroup = 0; rangeGroup < Order.Count; rangeGroup++)
        {
            PlanRange o = Order[rangeGroup];
            long off = o.Vcn * ClusterBytes;
            long n = o.Clusters * ClusterBytes;
            long first = off / Block;
            long end = FloorDiv(off + n - 1, Block) + 1;
            if (end <= first)
            {
                throw new PyValueException("max() arg is an empty sequence");
            }

            double c = 0.0;
            for (long b = first; b < end; b++)
            {
                c = Math.Max(c, cost.GetValueOrDefault(new BlockKey(o.Path, b), 0.0));
            }

            observedRanges.TryGetValue(o.Path, out List<(long Start, long End)>? sourceRanges);
            AppendPrefetchRanges(rows, o.Path, off, n, c, sourceRanges, rangeGroup);
        }

        return rows;
    }

    private static void AppendPrefetchRanges(List<TraceEvent> rows, string path, long offset, long length, double cost, List<(long Start, long End)>? ranges, long rangeGroup)
    {
        var pieces = new List<TraceEvent>();
        long end = offset + length;
        long at = offset;
        int index = ranges is null ? 0 : FirstRangeEndingAfter(ranges, at);

        while (at < end)
        {
            if (ranges is null || index >= ranges.Count || ranges[index].Start >= end)
            {
                pieces.Add(new TraceEvent(path, at, end - at, cost, Observed: false));
                break;
            }

            (long start, long rangeEnd) = ranges[index];
            if (rangeEnd <= at)
            {
                index++;
                continue;
            }

            if (start > at)
            {
                long gapEnd = Math.Min(end, start);
                pieces.Add(new TraceEvent(path, at, gapEnd - at, cost, Observed: false));
                at = gapEnd;
                continue;
            }

            long observedEnd = Math.Min(end, rangeEnd);
            pieces.Add(new TraceEvent(path, at, observedEnd - at, cost));
            at = observedEnd;
            if (at >= rangeEnd)
            {
                index++;
            }
        }

        rows.AddRange(pieces.Count > 1 ? pieces.Select(piece => piece with { RangeGroup = rangeGroup }) : pieces);
    }

    private static int FirstRangeEndingAfter(IReadOnlyList<(long Start, long End)> ranges, long offset)
    {
        int low = 0;
        int high = ranges.Count;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (ranges[mid].End <= offset)
            {
                low = mid + 1;
            }
            else
            {
                high = mid;
            }
        }

        return low;
    }

    /// 추적 기록에서 뽑은 읽기 전용 예열 범위: 계획과 같은 핫셋 예산으로 고릅니다.
    public static List<TraceEvent> PrefetchHotSetTrace(IReadOnlyList<IReadOnlyList<TraceEvent>> sessions, long budgetBytes)
    {
        List<BlockKey> selected = HotSet.Select(sessions, budgetBytes, HotSet.Block).Blocks;
        if (selected.Count == 0)
        {
            return [];
        }

        var keep = selected.ToHashSet();
        var costs = new Dictionary<BlockKey, double>();
        foreach (IReadOnlyList<TraceEvent> session in sessions)
        {
            foreach (BlockEvent e in TraceEvents.Validated(session, HotSet.Block))
            {
                for (long b = e.First; b <= e.Last; b++)
                {
                    var key = new BlockKey(e.Path, b);
                    if (keep.Contains(key))
                    {
                        costs[key] = Math.Max(costs.GetValueOrDefault(key, 0.0), e.Cost);
                    }
                }
            }
        }

        selected.Sort();
        var rows = new List<TraceEvent>();
        string? path = null;
        long first = 0;
        long last = -1;
        double cost = 0;

        void Flush()
        {
            if (path is not null)
            {
                rows.Add(new TraceEvent(path, checked(first * HotSet.Block), checked((last - first + 1) * HotSet.Block), cost));
            }
        }

        foreach (BlockKey key in selected)
        {
            if (path != key.Path || key.Block != last + 1 || last - first + 1 >= TraceEvents.MaxBlocksPerRequest)
            {
                Flush();
                path = key.Path;
                first = key.Block;
                cost = costs.GetValueOrDefault(key, 0.0);
            }
            else
            {
                cost = Math.Max(cost, costs.GetValueOrDefault(key, 0.0));
            }

            last = key.Block;
        }

        Flush();
        return rows;
    }

    /// 가변 파일이 재배치 판단에 영향을 주지 않도록 쓰는 안정 추적 기록 지문입니다.
    public static string TraceFingerprint(IReadOnlyList<TraceEvent> trace)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (TraceEvent e in trace)
        {
            sha.AppendData(Encoding.UTF8.GetBytes($"{e.Path}\n{e.Offset}\n{e.Length}\n"));
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static long FloorDiv(long a, long b) => a / b - (a % b < 0 ? 1 : 0);

    /// Python validate_plan: 계획 파일은 믿을 수 없는 입력이라 모양과 형을 검사합니다. 틀리면 PyValueException("malformed plan").
    public static PlanFile FromJson(object? root)
    {
        JObject plan = Obj(root);
        if (Field(plan, "version") is not long version || version != CurrentVersion)
        {
            throw Malformed();
        }

        JObject zone = Obj(Field(plan, "zone"));
        object? start = Field(zone, "start_lcn");
        long? startLcn = start is null ? null : UInt(start);
        var tasks = new List<PlanTask>();
        foreach (object? t in Arr(Field(plan, "tasks")))
        {
            JObject o = Obj(t);
            long clusters = UInt(Field(o, "clusters"));
            tasks.Add(new PlanTask(Str(Field(o, "path")), UInt(Field(o, "vcn")), clusters > 0 ? clusters : throw Malformed(), UInt(Field(o, "target_lcn"))));
        }

        var order = new List<PlanRange>();
        foreach (object? t in Arr(Field(plan, "order")))
        {
            JObject o = Obj(t);
            order.Add(new PlanRange(Str(Field(o, "path")), UInt(Field(o, "vcn")), UInt(Field(o, "clusters"))));
        }

        var fingerprints = new List<Fingerprint>();
        foreach ((string path, object? value) in Obj(Field(plan, "fingerprints")))
        {
            List<object?> pair = Arr(value);
            if (pair.Count != 2)
            {
                throw Malformed();
            }

            fingerprints.Add(new Fingerprint(path, SInt(pair[0]), SInt(pair[1])));
        }

        long clusterBytes = UInt(Field(plan, "cluster_bytes"));
        long block = UInt(Field(plan, "block"));
        if (clusterBytes <= 0 || block <= 0)
        {
            throw Malformed();
        }

        IReadOnlyDictionary<string, IReadOnlyList<AllocatedRange>> sparseAllocations = plan.TryGetValue("sparse_allocations", out object? sparse)
            ? ParseSparseAllocations(sparse) : new Dictionary<string, IReadOnlyList<AllocatedRange>>(StringComparer.Ordinal);
        return new PlanFile(version, Str(Field(plan, "origin_root")), Str(Field(plan, "volume")), clusterBytes, block,
            new PlanZone(startLcn, UInt(Field(zone, "clusters"))), tasks, order, fingerprints, Obj(Field(plan, "stats")))
        {
            SparseAllocations = sparseAllocations,
        };
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<AllocatedRange>> ParseSparseAllocations(object? value)
    {
        JObject raw = Obj(value);
        var result = new Dictionary<string, IReadOnlyList<AllocatedRange>>(StringComparer.Ordinal);
        foreach ((string path, object? entry) in raw)
        {
            List<AllocatedRange> ranges = [];
            foreach (object? item in Arr(entry))
            {
                List<object?> pair = Arr(item);
                if (pair.Count != 2)
                {
                    throw Malformed();
                }

                long vcn = UInt(pair[0]);
                long clusters = UInt(pair[1]);
                if (clusters == 0 || ranges.Count > 0 && vcn <= ranges[^1].Vcn + ranges[^1].Clusters)
                {
                    throw Malformed();
                }

                ranges.Add(new AllocatedRange(vcn, clusters));
            }

            if (ranges.Count == 0)
            {
                throw Malformed();
            }

            result.Add(path, ranges);
        }

        return result;
    }

    private static JObject SparseAllocationJson(IReadOnlyDictionary<string, IReadOnlyList<AllocatedRange>> allocations)
    {
        var sparse = new JObject();
        foreach ((string path, IReadOnlyList<AllocatedRange> ranges) in allocations.OrderBy(kv => kv.Key, CodePointComparer.Instance))
        {
            sparse.Add(path, ranges.Select(r => (object?)new List<object?> { r.Vcn, r.Clusters }).ToList());
        }

        return sparse;
    }

    private static PyValueException Malformed() => new("malformed plan");

    private static object? Field(JObject o, string key) => o.TryGetValue(key, out object? v) ? v : throw Malformed();

    private static JObject Obj(object? v) => v as JObject ?? throw Malformed();

    private static List<object?> Arr(object? v) => v as List<object?> ?? throw Malformed();

    private static string Str(object? v) => v as string ?? throw Malformed();

    private static long UInt(object? v) => v is long l && l >= 0 ? l : throw Malformed();

    private static long SInt(object? v) => v is long l ? l : throw Malformed();
}
