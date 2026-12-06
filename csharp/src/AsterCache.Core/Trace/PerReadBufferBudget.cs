namespace AsterCache.Core.Trace;

/// 읽기별 기록 버퍼의 서비스 전체 예산: 동시에 둘 (한 개 16 MiB, 합 32 MiB). 예산이 없으면 그 수집기는 버퍼 없이 기록하지 못한 건수만 세며 돌고 기존 요약 수집은 그대로 합니다.
public sealed class PerReadBufferBudget(int maxBuffers = PerReadBufferBudget.DefaultMaxBuffers)
{
    public const int DefaultMaxBuffers = 2;

    /// 서비스 전체가 같이 쓰는 예산.
    public static PerReadBufferBudget Shared { get; } = new();

    private int _held;

    public int Held => Volatile.Read(ref _held);

    /// 예산이 남아 있으면 reads 칸짜리 버퍼를 만들어 돌려주고, 없으면 null.
    public PerReadBufferLease? TryAcquire(int reads)
    {
        while (true)
        {
            int held = Volatile.Read(ref _held);
            if (held >= maxBuffers)
            {
                return null;
            }

            if (Interlocked.CompareExchange(ref _held, held + 1, held) == held)
            {
                return new PerReadBufferLease(this, new PerReadDiskRead[reads]);
            }
        }
    }

    internal void Return() => Interlocked.Decrement(ref _held);
}

/// 예산에서 받은 버퍼. Release 는 여러 번 불려도 한 번만 예산을 돌려주고, 놓친 것은 수거될 때 돌려줍니다.
public sealed class PerReadBufferLease
{
    private readonly PerReadBufferBudget _budget;
    private int _released;

    internal PerReadBufferLease(PerReadBufferBudget budget, PerReadDiskRead[] records)
    {
        _budget = budget;
        Records = records;
    }

    ~PerReadBufferLease() => Release();

    public PerReadDiskRead[] Records { get; }

    public bool Released => Volatile.Read(ref _released) != 0;

    public void Release()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _budget.Return();
            GC.SuppressFinalize(this);
        }
    }
}
