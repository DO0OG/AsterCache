using System.ComponentModel;
using System.Runtime.InteropServices;
using AsterCache.Core.Prefetch;
using AsterCache.Windows.Native;

namespace AsterCache.Windows;

/// 옮기면 안 되는 파일 판정. Python mover.file_attrs / skip_reason.
public static class FileGuards
{
    /// FILE_ATTRIBUTE_SPARSE_FILE
    public const uint SparseAttribute = FileHoldRules.SparseAttribute;

    // 디렉터리, 오프라인, 스파스, 재해석 지점, 압축, 암호화: 일반 호출 경로의 제외 속성입니다. 판정 순서는 Python dict 순서.
    // https://learn.microsoft.com/en-us/windows/win32/fileio/file-attribute-constants
    private static readonly (uint Bit, string Name)[] SkipAttrs =
    {
        (0x10, "directory"), (0x1000, "offline"), (SparseAttribute, "sparse"), (0x400, "reparse"), (0x800, "compressed"), (0x4000, "encrypted"),
    };

    private const string UnreadablePrefix = "attrs_unreadable: ";

    public static uint FileAttributes(string path)
    {
        uint a = NativeMethods.GetFileAttributesW(path);
        if (a == Win32.InvalidFileAttributes)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        return a;
    }

    /// 스파스 속성 (FILE_ATTRIBUTE_SPARSE_FILE) 인가. 조회할 수 없으면 추측하지 않고 false. attrFn 으로 속성 조회를 바꿀 수 있습니다 (테스트용).
    public static bool IsSparse(string path, Func<string, uint>? attrFn = null)
    {
        try
        {
            return FileHoldRules.IsSparse((attrFn ?? FileAttributes)(path));
        }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// 적용이 건너뛰는 파일인가 (SkipReason 이 있음). 배치 판정이 이런 파일을 남은 이동으로 세지 않게 하는 데 씁니다.
    /// 속성을 읽지 못한 경우 (파일 없음·접근 거부·볼륨 미준비) 는 일시적일 수 있어 false 입니다. 그런 파일은 판정이 계속 "모름" 으로 셉니다.
    public static bool Unmovable(string path) => Unmovable(path, null);

    /// attrFn 으로 속성 조회를 바꿀 수 있습니다 (테스트용).
    public static bool Unmovable(string path, Func<string, uint>? attrFn) =>
        SkipReason(path, attrFn) is { } reason && !reason.StartsWith(UnreadablePrefix, StringComparison.Ordinal);

    /// 옮기면 안 되는 이유 (압축·스파스·암호화 등), 없으면 null. attrFn 으로 속성 조회를 바꿀 수 있습니다 (테스트용).
    public static string? SkipReason(string path, Func<string, uint>? attrFn = null)
        => SkipReason(path, attrFn, allowSparseOnly: false);

    /// 재배치에서만 스파스 속성 단독 파일을 허용합니다. 다른 제외 속성이 함께 있으면 기존 이유로 제외합니다.
    public static string? RelocationSkipReason(string path, Func<string, uint>? attrFn = null)
        => SkipReason(path, attrFn, allowSparseOnly: true);

    private static string? SkipReason(string path, Func<string, uint>? attrFn, bool allowSparseOnly)
    {
        uint a;
        try
        {
            a = (attrFn ?? FileAttributes)(path);
        }
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException)
        {
            return UnreadablePrefix + e.Message;
        }

        foreach ((uint bit, string name) in SkipAttrs)
        {
            if (allowSparseOnly && bit == SparseAttribute && (a & SparseAttribute) != 0
                && (a & (0x10u | 0x1000u | 0x400u | 0x800u | 0x4000u)) == 0)
            {
                continue;
            }

            if ((a & bit) != 0)
            {
                return name;
            }
        }

        return null;
    }

    /// 재배치 배치 검사에서 적용할 수 없는 파일인가.
    public static bool RelocationUnmovable(string path) => RelocationUnmovable(path, null);

    public static bool RelocationUnmovable(string path, Func<string, uint>? attrFn) =>
        RelocationSkipReason(path, attrFn) is { } reason && !reason.StartsWith(UnreadablePrefix, StringComparison.Ordinal);
}
