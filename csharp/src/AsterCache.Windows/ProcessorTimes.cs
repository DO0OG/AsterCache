using System.Buffers.Binary;
using System.Runtime.InteropServices;
using AsterCache.Windows.Native;

namespace AsterCache.Windows;

/// 논리 프로세서 하나의 시간 누계 (100 ns): Idle 은 유휴, Busy 는 커널 + 사용자 시간 (유휴 포함이라 흐른 시간과 같음), Dpc·Interrupt 는 커널 시간 안에서 DPC 와 인터럽트를 처리한 시간.
public readonly record struct ProcessorTime(long Idle, long Busy, long Dpc, long Interrupt);

/// 앞뒤 누계의 차이로 구한 한 초의 값 (%): 가장 바쁜 논리 프로세서의 사용률, 모든 프로세서의 흐른 시간 합 대비 DPC·인터럽트 시간.
public readonly record struct ProcessorUsage(double BusiestPct, double DpcPct, double InterruptPct);

/// 논리 프로세서별 시간 (NtQuerySystemInformation SystemProcessorPerformanceInformation): 프로세스를 열지 않는 시스템 통계이고 권한이 필요 없습니다.
public static unsafe partial class ProcessorTimes
{
    private const int SystemProcessorPerformanceInformation = 8;
    private const int EntryBytes = 48; // IdleTime, KernelTime, UserTime, DpcTime, InterruptTime (8 바이트 5 개) + InterruptCount (4) + 정렬 4
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const ushort AllProcessorGroups = 0xFFFF;

    /// 지금의 누계, 읽을 수 없으면 null. 버퍼 크기가 프로세서 수와 정확히 맞아야 해서 틀리면 돌려받은 크기로 한 번 더 부릅니다.
    /// 이 조회는 프로세서 그룹 하나 (호출 스레드의 프로세서 그룹) 만 돌려주므로, 활성 프로세서 수보다 적게 읽었으면 (프로세서 그룹이 둘 이상인 PC) 일부만 반영한 값을 쓰지 않도록 null 입니다.
    /// shortcut: 그룹이 둘 이상이면 프로세서 세 열을 비움, 그룹별 조회가 필요해지면 그룹마다 따로 읽어 합침.
    public static ProcessorTime[]? Query()
    {
        uint active = GetActiveProcessorCount(AllProcessorGroups);
        ProcessorTime[]? times = QueryGroupZero(active);
        return times is not null && times.Length == active ? times : null;
    }

    /// 첫 버퍼 크기: 시스템 전체의 활성 프로세서 수 기준입니다. Environment.ProcessorCount 는 프로세스 선호도를 따라 줄어들어, 일부 코어에 묶인 프로세스에서는 결과 길이 확인이 어긋났습니다.
    internal static uint BufferBytes(uint activeProcessors) => activeProcessors * EntryBytes;

    private static ProcessorTime[]? QueryGroupZero(uint active)
    {
        uint size = BufferBytes(active);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            byte[] buffer = new byte[size];
            int status;
            uint returned;
            fixed (byte* p = buffer)
            {
                status = NativeMethods.NtQuerySystemInformation(SystemProcessorPerformanceInformation, (nuint*)p, size, out returned);
            }

            if (status >= 0)
            {
                return Parse(buffer.AsSpan(0, (int)Math.Min(returned, size)));
            }

            if (status != StatusInfoLengthMismatch || returned == 0 || returned == size)
            {
                return null;
            }

            size = returned;
        }

        return null;
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint GetActiveProcessorCount(ushort groupNumber);

    /// 조회 결과 (프로세서마다 48 바이트) 를 프로세서별 누계로 풉니다.
    public static ProcessorTime[] Parse(ReadOnlySpan<byte> bytes)
    {
        var result = new ProcessorTime[bytes.Length / EntryBytes];
        for (int i = 0; i < result.Length; i++)
        {
            ReadOnlySpan<byte> e = bytes.Slice(i * EntryBytes, EntryBytes);
            result[i] = new ProcessorTime(BinaryPrimitives.ReadInt64LittleEndian(e), BinaryPrimitives.ReadInt64LittleEndian(e[8..]) + BinaryPrimitives.ReadInt64LittleEndian(e[16..]),
                BinaryPrimitives.ReadInt64LittleEndian(e[24..]), BinaryPrimitives.ReadInt64LittleEndian(e[32..]));
        }

        return result;
    }

    /// 두 조회의 차이로 한 초의 값을 구합니다. 프로세서 수가 다르거나 흐른 시간이 없으면 null, 누계가 줄어든 프로세서는 뺍니다.
    public static ProcessorUsage? Usage(ProcessorTime[] before, ProcessorTime[] after)
    {
        if (before.Length != after.Length)
        {
            return null;
        }

        double busiest = 0;
        long elapsed = 0;
        long dpc = 0;
        long interrupt = 0;
        for (int i = 0; i < after.Length; i++)
        {
            long total = after[i].Busy - before[i].Busy;
            long idle = after[i].Idle - before[i].Idle;
            long dpcDelta = after[i].Dpc - before[i].Dpc;
            long interruptDelta = after[i].Interrupt - before[i].Interrupt;
            if (total <= 0 || idle < 0 || dpcDelta < 0 || interruptDelta < 0)
            {
                continue;
            }

            busiest = Math.Max(busiest, Math.Clamp(100.0 * (1.0 - ((double)idle / total)), 0, 100));
            elapsed += total;
            dpc += dpcDelta;
            interrupt += interruptDelta;
        }

        return elapsed > 0 ? new ProcessorUsage(busiest, Math.Min(100, 100.0 * dpc / elapsed), Math.Min(100, 100.0 * interrupt / elapsed)) : null;
    }
}
