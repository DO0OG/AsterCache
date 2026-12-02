namespace AsterCache.Core.Prefetch;

public static class FileHoldRules
{
    public const uint SparseAttribute = 0x200;
    public const uint CompressedAttribute = 0x800;

    public static bool IsSparse(uint attributes) => (attributes & SparseAttribute) != 0;

    public static bool IsCompressed(uint attributes) => (attributes & CompressedAttribute) != 0;

    public static bool IsSmall(long length, long minimumBytes) => length < minimumBytes;

    public static bool IsExecutableImage(ReadOnlySpan<byte> head) => head.Length == 2 && head[0] == (byte)'M' && head[1] == (byte)'Z';
}
