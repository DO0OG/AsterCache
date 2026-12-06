using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using AsterCache.Core.Model;
using AsterCache.Core.Prefetch;
using AsterCache.Windows.Native;

namespace AsterCache.Windows;

/// NTFS 파일의 물리 배치 (FSCTL_GET_RETRIEVAL_POINTERS, 관리자 불필요). Python prefetch/layout.py 포팅.
///
/// 출력 버퍼 (RETRIEVAL_POINTERS_BUFFER, https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-retrieval_pointers_buffer):
///   DWORD ExtentCount; (4바이트 패딩) LARGE_INTEGER StartingVcn;
///   struct { LARGE_INTEGER NextVcn; LARGE_INTEGER Lcn; } Extents[ExtentCount];
/// extent i 는 VCN [앞 NextVcn (처음은 StartingVcn), NextVcn) 을 포함하고, Lcn -1 은 스파스 구멍.
/// 입력 (STARTING_VCN_INPUT_BUFFER, https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-starting_vcn_input_buffer): LARGE_INTEGER StartingVcn.
public static class FileLayout
{
    private const int Header = 16; // ExtentCount + 패딩 + StartingVcn
    private const int MaxChunkExtents = 4096;
    private const int MaxIterations = 100000; // ERROR_MORE_DATA 반복 상한

    /// 파일이 놓인 볼륨의 클러스터 바이트 수, 실패하면 null.
    public static int? ClusterBytes(string path) => ClusterBytes(path, null);

    // scope 가 있으면 같은 폴더 파일의 볼륨 루트 조회 (GetVolumePathNameW, 조회 하나가 1 ms 안팎으로 가장 비쌈) 와 같은 볼륨 루트의 클러스터 조회를 그 범위 안에서 한 번만 함
    private static unsafe int? ClusterBytes(string path, ClusterScope? scope)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? rootName = scope is not null && IsPlainFile(full) && Path.GetDirectoryName(full) is { Length: > 0 } dir
                ? scope.RootOf(dir, () => VolumeRoot(dir)) // 폴더가 같으면 볼륨도 같음: 파일 자체가 링크일 때만 파일 경로로 따로 물음
                : VolumeRoot(full);
            if (rootName is null)
            {
                return null;
            }

            return scope is null ? QueryClusterBytes(rootName) : scope.Get(rootName, () => QueryClusterBytes(rootName));
        }
        catch (Exception e) when (IsExpected(e))
        {
            return null;
        }
    }

    private static unsafe string? VolumeRoot(string path)
    {
        char* root = stackalloc char[1024];
        return NativeMethods.GetVolumePathNameW(path, root, 1024) ? new string(root) : null;
    }

    // 속성을 읽었고 파일 자체가 링크 (0x400) 가 아닐 때만 폴더로 대신함: 링크이거나 속성을 못 읽으면 볼륨 판정이 폴더와 다를 수 있어 파일 경로로 직접 물음
    private static bool IsPlainFile(string path) => IsPlainAttributes(NativeMethods.GetFileAttributesW(path));

    internal static bool IsPlainAttributes(uint attributes) => attributes != 0xFFFFFFFF && (attributes & 0x400) == 0;

    private static int? QueryClusterBytes(string root) =>
        NativeMethods.GetDiskFreeSpaceW(root, out uint spc, out uint bps, out _, out _) ? checked((int)(spc * bps)) : null;

    /// VCN 순 extent 목록. 실패하거나 스파스 구멍이 있으면 null, 빈 목록은 디스크 extent 없음 (MFT 상주·빈 파일).
    public static IReadOnlyList<Extent>? Extents(string path)
    {
        try
        {
            using Microsoft.Win32.SafeHandles.SafeFileHandle h = NativeMethods.CreateFileW(
                Path.GetFullPath(path), Win32.FileReadAttributes, Win32.ShareAll, 0, Win32.OpenExisting, 0, 0);
            return h.IsInvalid ? null : ReadExtents(h);
        }
        catch (Exception e) when (IsExpected(e))
        {
            return null;
        }
    }

    /// 할당된 구간만 VCN 순으로 (스파스·압축 구멍은 건너뜀), 실패하면 null, 빈 목록은 디스크 extent 없음. 구멍이 있는 파일도 쓸 수 있는 집계 변환용이라 Extents 와 의미가 다릅니다 (그쪽은 구멍이 있으면 null).
    public static IReadOnlyList<Extent>? AllocatedExtents(string path)
    {
        try
        {
            using Microsoft.Win32.SafeHandles.SafeFileHandle h = NativeMethods.CreateFileW(
                Path.GetFullPath(path), Win32.FileReadAttributes, Win32.ShareAll, 0, Win32.OpenExisting, 0, 0);
            return h.IsInvalid ? null : ReadExtents(h, skipHoles: true);
        }
        catch (Exception e) when (IsExpected(e))
        {
            return null;
        }
    }

    /// 재배치용 배치입니다. 스파스 파일만 할당 구간을 반환하며, 다른 파일의 Extents 의미는 유지합니다.
    public static IReadOnlyList<Extent>? RelocationExtents(string path)
    {
        if (!FileGuards.IsSparse(path))
        {
            return Extents(path);
        }

        return FileGuards.RelocationSkipReason(path) is null ? AllocatedExtents(path) : null;
    }

    /// Python prefetch.cli._layout: extent 도 클러스터 크기도 알 때만 값을 돌려줍니다.
    public static FileLayoutInfo? Get(string path)
    {
        IReadOnlyList<Extent>? ext = Extents(path);
        int? cs = ext is null ? null : ClusterBytes(path, ClusterScope.Current);
        return ext is not null && cs is > 0 ? new FileLayoutInfo(ext, cs.Value) : null;
    }

    private static unsafe List<Extent>? ReadExtents(Microsoft.Win32.SafeHandles.SafeFileHandle h, bool skipHoles = false)
    {
        var output = new List<Extent>();
        long start = 0;
        byte[] buf = new byte[Header + 16 * MaxChunkExtents];
        Span<byte> input = stackalloc byte[8];
        for (int iteration = 0; iteration < MaxIterations; iteration++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(input, start);
            bool ok;
            int err = 0;
            fixed (byte* pin = input)
            fixed (byte* pout = buf)
            {
                ok = NativeMethods.DeviceIoControl(h, Win32.FsctlGetRetrievalPointers, pin, 8, pout, (uint)buf.Length, out _, 0);
                if (!ok)
                {
                    err = Marshal.GetLastPInvokeError();
                }
            }

            if (!ok && err != Win32.ErrorMoreData)
            {
                return null;
            }

            uint count = BinaryPrimitives.ReadUInt32LittleEndian(buf);
            long vcn = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(8));
            if (count > MaxChunkExtents)
            {
                return null;
            }

            for (int i = 0; i < count; i++)
            {
                long next = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(Header + 16 * i));
                long lcn = BinaryPrimitives.ReadInt64LittleEndian(buf.AsSpan(Header + 16 * i + 8));
                if (lcn < 0)
                {
                    if (!skipHoles)
                    {
                        return null; // 스파스·압축 구멍: 쓸 수 있는 물리 순서 없음
                    }
                }
                else
                {
                    output.Add(new Extent(vcn, lcn, next - vcn));
                }

                vcn = next;
            }

            if (ok)
            {
                return output;
            }

            if (count == 0)
            {
                return null;
            }

            start = vcn;
        }

        return null;
    }

    private static bool IsExpected(Exception e) =>
        e is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException or Win32Exception or OverflowException;
}
