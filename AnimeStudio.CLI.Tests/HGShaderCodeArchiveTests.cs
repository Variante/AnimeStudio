using System.Buffers.Binary;
using System.Text;
using AnimeStudio.Endfield;

internal static class HGShaderCodeArchiveTests
{
    public static void Run()
    {
        TestStreamingTailReadsOneRecordPerPackage();
        TestStreamingTailRejectsWrongCount();
        TestStreamingTailRejectsNonArchivePath();
        TestDetectEncoding();
    }

    private const string Path = "archive:/CAB-3e1b94944746f39d900a45a92ae194ba/CAB-3e1b94944746f39d900a45a92ae194ba.resS";

    // HGWindMotorInjection's three archive placements.
    private static readonly (long Offset, uint Size)[] Wind = { (0, 1570), (1584, 1971), (3568, 1970) };

    private static byte[] BuildObject(byte[] prefix, (long Offset, uint Size)[] records, string path)
    {
        var pathBytes = Encoding.UTF8.GetBytes(path);
        var recordSize = 16 + ((pathBytes.Length + 3) & ~3);
        var raw = new byte[prefix.Length + records.Length * recordSize];
        prefix.CopyTo(raw, 0);
        var position = prefix.Length;
        foreach (var (offset, size) in records)
        {
            BinaryPrimitives.WriteInt64LittleEndian(raw.AsSpan(position), offset);
            BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(position + 8), size);
            BinaryPrimitives.WriteInt32LittleEndian(raw.AsSpan(position + 12), pathBytes.Length);
            pathBytes.CopyTo(raw, position + 16);
            position += recordSize;
        }
        return raw;
    }

    private static void TestStreamingTailReadsOneRecordPerPackage()
    {
        var prefix = new byte[200];
        new Random(7).NextBytes(prefix);
        var raw = BuildObject(prefix, Wind, Path);
        var placements = HGShaderCodeArchive.ReadStreamingTail(raw, 3, out var error)
            ?? throw new InvalidOperationException($"tail not read: {error}");
        for (int i = 0; i < Wind.Length; i++)
        {
            if (placements[i].Offset != Wind[i].Offset || placements[i].Size != Wind[i].Size || placements[i].Path != Path)
                throw new InvalidOperationException($"placement {i} mismatch: {placements[i].Offset}+{placements[i].Size} {placements[i].Path}");
        }
    }

    private static void TestStreamingTailRejectsWrongCount()
    {
        var raw = BuildObject(new byte[64], Wind[..2], Path);
        // Three packages but only two records: the third-from-last slot is prefix bytes.
        if (HGShaderCodeArchive.ReadStreamingTail(raw, 3, out _) != null)
            throw new InvalidOperationException("tail with too few records must be rejected");
    }

    private static void TestStreamingTailRejectsNonArchivePath()
    {
        var raw = BuildObject(new byte[64], Wind, "CAB-3e1b94944746f39d900a45a92ae194ba.resS");
        if (HGShaderCodeArchive.ReadStreamingTail(raw, 3, out var error) != null || string.IsNullOrEmpty(error))
            throw new InvalidOperationException("tail without archive:/ path must be rejected with a reason");
    }

    private static void TestDetectEncoding()
    {
        if (HGShaderCodeArchive.DetectEncoding(Encoding.ASCII.GetBytes("DXBC0000")) != "DXBC")
            throw new InvalidOperationException("DXBC not detected");
        if (HGShaderCodeArchive.DetectEncoding(new byte[] { 0x03, 0x02, 0x23, 0x07, 0, 0, 0, 0 }) != "SPIRV")
            throw new InvalidOperationException("SPIR-V not detected");
        if (HGShaderCodeArchive.DetectEncoding(new byte[8]) != "unknown")
            throw new InvalidOperationException("unknown encoding must be reported");
    }
}
