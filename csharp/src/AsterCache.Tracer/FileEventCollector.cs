using AsterCache.Core.Trace;

namespace AsterCache.Tracer;

/// 대상 프로세스 트리의 파일 열기·읽기 (요청과 완료)·닫기를 플레이 전체에 대해 RecordSpool 로 흘려 보냅니다 (파일 `.fileio.bin` 의 원자료).
/// 모든 호출은 ETW 처리 스레드 하나에서 오므로 잠금이 없고, 끝난 뒤 Complete 만 다른 스레드에서 부릅니다.
/// 읽기 요청은 완료 이벤트 (FileIOOperationEnd, 같은 IRP 주소) 가 올 때까지 짝 대기 표에 두었다가 완료 시각을 붙여 내보냅니다.
/// 수집이 끝날 때까지 완료 이벤트가 오지 않은 읽기는 완료 시각 0 으로 내보냅니다: 그 수가 "완료 이벤트가 오지 않는 읽기" 의 실측입니다.
/// 대기 표가 차서 내보내야 하거나 같은 IRP 주소가 겹쳐 앞 요청을 밀어낸 읽기는 완료 여부를 알 수 없으므로 표시 1 (CompletionUnknown) 을 붙여 위의 실측에 섞이지 않게 합니다.
/// 열기 이벤트의 커널 파일 객체 주소는 저장하지 않고, 이 수집기 안에서만 쓰는 열기 번호로 바꿉니다.
/// 파일 이름은 열기 이벤트 (파일 객체 기준) 와 이름 이벤트 (파일 키 기준) 로 풀고, 대상 프로세스의 이벤트에 쓰인 이름만 이름 표 (번호 1부터) 에 담습니다.
/// 한계: 객체·파일 키 이름 표는 MaxMappedNames 에서 새 항목을 받지 않고 (이후 처음 보는 파일은 이름 번호 0), 이름 표는 MaxNames 개까지입니다. 게임이 그보다 많은 파일을 쓰면 상한을 올립니다.
internal sealed class FileEventCollector
{
    public const int MaxMappedNames = 1 << 16;
    public const int MaxNames = 100_000;
    public const int MaxPendingReads = 8192;

    private readonly RecordSpool<FileEventRecord> _spool;
    private readonly ProcessTree _tree;
    private readonly Func<string, string> _toDosPath;
    private readonly Dictionary<ulong, string> _nameByKey = [];
    private readonly Dictionary<ulong, string> _nameByObject = [];
    private readonly Dictionary<string, uint> _ids = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _names = [];
    private readonly Dictionary<ulong, FileEventRecord> _pending = [];
    private readonly Dictionary<ulong, long> _targetObjects = []; // 대상 프로세스가 연 파일 객체 → 이 수집기 안의 열기 번호 (닫기 이벤트를 내보낼 대상)
    private long _nextOpenNumber = 1;
    private long _completionUnknownReads;
    private long _readsWithoutCompletion;
    private long _observationEndTick = long.MaxValue;

    public FileEventCollector(RecordSpool<FileEventRecord> spool, ProcessTree tree, Func<string, string> toDosPath)
    {
        _spool = spool;
        _tree = tree;
        _toDosPath = toDosPath;
    }

    public RecordSpool<FileEventRecord> Spool => _spool;

    /// 대기 표 넘침·IRP 겹침으로 완료 여부를 알 수 없게 된 읽기 수.
    public long CompletionUnknownReads => _completionUnknownReads;

    public IReadOnlyList<string> Names => _names;

    /// 관찰이 끝난 뒤 (게임 종료 시각) 에 들어오는 이벤트를 버립니다.
    public void StopObservationAt(long endTick) => Interlocked.Exchange(ref _observationEndTick, endTick);

    public void OnName(ulong key, string? name)
    {
        if (!string.IsNullOrEmpty(name) && (_nameByKey.Count < MaxMappedNames || _nameByKey.ContainsKey(key)))
        {
            _nameByKey[key] = name;
        }
    }

    public void OnCreate(long qpc, int pid, ulong fileObject, string? name, uint createOptions, uint shareAccess, uint createDisposition)
    {
        if (!string.IsNullOrEmpty(name) && (_nameByObject.Count < MaxMappedNames || _nameByObject.ContainsKey(fileObject)))
        {
            _nameByObject[fileObject] = name;
        }

        if (!_tree.IsTarget(pid) || qpc > Interlocked.Read(ref _observationEndTick))
        {
            return;
        }

        long openNumber = _nextOpenNumber++;
        if (_targetObjects.Count < MaxMappedNames)
        {
            _targetObjects[fileObject] = openNumber;
        }

        Emit(new FileEventRecord(qpc, 0, openNumber, IdOf(name), 0, createOptions, shareAccess, createDisposition, FileEventKind.Open, _tree.Attribution(pid)), qpc);
    }

    public void OnRead(long qpc, int pid, ulong irp, ulong fileObject, ulong key, long offset, int size, uint ioFlags)
    {
        if (!_tree.IsTarget(pid) || qpc > Interlocked.Read(ref _observationEndTick))
        {
            return;
        }

        string? name = _nameByKey.GetValueOrDefault(key) ?? _nameByObject.GetValueOrDefault(fileObject);
        var record = new FileEventRecord(qpc, 0, offset, IdOf(name), unchecked((uint)size), ioFlags, 0, 0, FileEventKind.Read, _tree.Attribution(pid));
        if (_pending.Remove(irp, out FileEventRecord overwritten))
        {
            EmitUnknown(overwritten, qpc); // 같은 IRP 주소의 새 요청이 와서 앞 요청의 완료를 짝지을 수 없음
        }
        else if (_pending.Count >= MaxPendingReads)
        {
            FlushPending(qpc, unknown: true); // 대기 표가 가득 참: 완료 여부를 알 수 없는 읽기로 내보냄
        }

        _pending[irp] = record;
    }

    public void OnOperationEnd(long qpc, ulong irp, int ntStatus, ulong extraInfo)
    {
        if (_pending.Remove(irp, out FileEventRecord record))
        {
            if (qpc > Interlocked.Read(ref _observationEndTick))
            {
                Emit(record, qpc); // 관찰이 끝난 뒤에 완료됐으므로 요청만 남기고 완료 시각은 저장하지 않음 (완료가 오지 않은 읽기로 셈하지 않음)
                return;
            }

            Emit(record with { EndQpc = qpc, Status = unchecked((uint)ntStatus), ExtraInfo = unchecked((uint)extraInfo) }, qpc);
        }
    }

    public void OnClose(long qpc, ulong fileObject)
    {
        _ = _nameByObject.Remove(fileObject, out string? name);
        if (_targetObjects.Remove(fileObject, out long openNumber) && qpc <= Interlocked.Read(ref _observationEndTick))
        {
            Emit(new FileEventRecord(qpc, 0, openNumber, IdOf(name), 0, 0, 0, 0, FileEventKind.Close, ReadProcessAttribution.GameTree), qpc);
        }
    }

    /// 수집을 마칩니다: 완료를 받지 못한 읽기를 완료 시각 0 으로 내보내고 목록을 돌려줍니다.
    public SpooledRecords<FileEventRecord> Complete(out long readsWithoutCompletion)
    {
        FlushPending(0, unknown: false);
        readsWithoutCompletion = _readsWithoutCompletion;
        return _spool.Complete();
    }

    private void FlushPending(long stamp, bool unknown)
    {
        foreach (FileEventRecord record in _pending.Values)
        {
            if (unknown)
            {
                EmitUnknown(record, stamp);
            }
            else
            {
                Emit(record, record.Qpc);
                _readsWithoutCompletion++;
            }
        }

        _pending.Clear();
    }

    private void EmitUnknown(in FileEventRecord record, long stamp)
    {
        _completionUnknownReads++;
        Emit(record with { Reserved = 1 }, stamp);
    }

    private void Emit(in FileEventRecord record, long stamp) => _ = _spool.Add(record, stamp);

    // 대상 프로세스의 이벤트에 쓰인 이름만 DOS 경로로 바꿔 표에 담습니다 (이름이 없거나 표가 차면 0).
    private uint IdOf(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return 0;
        }

        if (_ids.TryGetValue(name, out uint id))
        {
            return id;
        }

        if (_names.Count >= MaxNames)
        {
            return 0;
        }

        _names.Add(_toDosPath(name));
        _ids[name] = id = (uint)_names.Count;
        return id;
    }
}
