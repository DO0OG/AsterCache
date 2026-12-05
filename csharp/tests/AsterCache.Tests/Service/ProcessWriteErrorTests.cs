using AsterCache.Service;
using AsterCache.Windows;
using Xunit;

namespace AsterCache.Tests.Service;

/// 프로세스 쓰기 실패의 분류 (Win32 오류·NTSTATUS) 와 "그 밖" 실패의 오류 번호 집계.
public sealed class ProcessWriteErrorTests
{
    [Theory]
    [InlineData(true, 0, WriteResult.Done)]
    [InlineData(false, 5, WriteResult.Denied)]
    [InlineData(false, 8, WriteResult.Failed)]
    public void Win32WriteResultsAreClassified(bool succeeded, int lastError, WriteResult expected)
    {
        Assert.Equal(expected, ProcessMemory.ClassifyWin32Write(succeeded, lastError, out ProcessWriteError error));
        Assert.Equal(succeeded ? string.Empty : $"Win32 {lastError}", error.CodeText);
    }

    [Theory]
    [InlineData(0, WriteResult.Done, "")]
    [InlineData(1, WriteResult.Done, "")] // 양수 (정보 상태) 도 성공
    [InlineData(unchecked((int)0xC0000022), WriteResult.Denied, "NTSTATUS 0xC0000022")]
    [InlineData(unchecked((int)0xC0000008), WriteResult.Failed, "NTSTATUS 0xC0000008")]
    public void NtStatusWriteResultsAreClassified(int status, WriteResult expected, string text)
    {
        Assert.Equal(expected, ProcessMemory.ClassifyNtStatusWrite(status, out ProcessWriteError error));
        Assert.Equal(text, error.CodeText);
    }

    [Fact]
    public void EachOtherFailureCodeIsListedOnceAndDeniedIsNotOther()
    {
        var tally = new YieldTally();
        tally.Count(new ProcessWriteOutcome(WriteResult.Failed, new ProcessWriteError(Win32Error: 8)));
        tally.Count(new ProcessWriteOutcome(WriteResult.Failed, new ProcessWriteError(Win32Error: 8)));
        tally.Count(new ProcessWriteOutcome(WriteResult.Failed, new ProcessWriteError(NtStatus: unchecked((int)0xC0000008))));
        tally.Count(new ProcessWriteOutcome(WriteResult.Denied, new ProcessWriteError(Win32Error: 5)));

        Assert.Equal(3, tally.Other);
        Assert.Equal(1, tally.Denied);
        Assert.Equal("4 failed (1 access denied, 0 ended, 3 other: NTSTATUS 0xC0000008, Win32 8)", tally.FailureText);

        tally.Clear();
        Assert.Equal("0 failed (0 access denied, 0 ended, 0 other)", tally.FailureText);
    }
}
