using System.Diagnostics;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 실제 Windows 호출: 시험이 직접 띄운 자식 프로세스에만 되돌리기를 시도합니다. 생성 시각이 다르거나 없는 프로세스면 Ended,
/// 서비스가 낮추지 않은 값이면 Changed 로 쓰지 않고, 서비스가 설정한 값이면 원래 값을 쓰는지 봅니다. 관리자 권한은 필요 없습니다 (같은 사용자의 프로세스).
[Trait("Category", "Live")]
public sealed class ProcessRestoreLiveTests
{
    [Fact]
    public void RestoreEndsForAStaleOrMissingProcessLeavesAnUnloweredChildAloneAndWritesTheCpuClassBack()
    {
        using Process child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 30 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            int pid = child.Id;
            long created = ProcessMemory.Describe(pid)!.Value.Created;
            int memory = ProcessMemory.MemoryPriority(pid)!.Value;
            int io = ProcessMemory.IoPriority(pid)!.Value;

            // 생성 시각이 다르면 (번호를 다른 프로세스가 이어받은 경우) 쓰지 않음
            Assert.Equal(WriteResult.Ended, ProcessMemory.RestoreMemoryPriority(pid, created + 1, memory, out _));
            Assert.Equal(WriteResult.Ended, ProcessMemory.RestoreIoPriority(pid, created + 1, io, out _));
            Assert.Equal(WriteResult.Ended, ProcessMemory.RestoreCpuPriorityClass(pid, created + 1, ProcessMemory.CpuClassNormal, out _));

            // 없는 번호
            Assert.Equal(WriteResult.Ended, ProcessMemory.RestoreMemoryPriority(1 << 30, created, memory, out _));

            // 낮추지 않았으니 현재 값은 서비스가 쓴 값이 아님: 쓰지 않음
            Assert.Equal(WriteResult.Changed, ProcessMemory.RestoreMemoryPriority(pid, created, memory, out _));
            Assert.Equal(WriteResult.Changed, ProcessMemory.RestoreIoPriority(pid, created, io, out _));
            Assert.Equal(WriteResult.Changed, ProcessMemory.RestoreCpuPriorityClass(pid, created, ProcessMemory.CpuClassNormal, out _));

            // 서비스가 설정한 값 (보통 이하) 이면 원래 값을 씀
            child.PriorityClass = ProcessPriorityClass.BelowNormal;
            Assert.Equal(ProcessMemory.CpuClassBelowNormal, ProcessMemory.CpuPriorityClass(pid));
            Assert.Equal(WriteResult.Done, ProcessMemory.RestoreCpuPriorityClass(pid, created, ProcessMemory.CpuClassNormal, out _));
            Assert.Equal(ProcessMemory.CpuClassNormal, ProcessMemory.CpuPriorityClass(pid));
        }
        finally
        {
            child.Kill();
        }
    }
}
