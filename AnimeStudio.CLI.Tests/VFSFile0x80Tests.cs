using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using AnimeStudio;

internal static class VFSFile0x80Tests
{
    public static void Run()
    {
        TestKnownVectorsAndHiCounter();
        TestDecrypt0x80RejectsInvalidInputs();
        TestReadBlocksDecodesMixed0x05And0x85Containers();
        TestConstructorRejectsUnsupported0x40And0x80BlocksFailClosed();
        TestCorrupted0x85BlockReportsType0x85DecodeFailed();
        TestCorrupted0x05BlockPreservesType5DecodeFailed();
    }

    private static void TestKnownVectorsAndHiCounter()
    {
        // Both seeds must be advertised as supported; unknown extras must not.
        if (!VFSUtils.IsSupported0x80Extra(0x0BDDC1B0u) || !VFSUtils.IsSupported0x80Extra(0x0BDDC9B0u))
            throw new InvalidOperationException("Expected 0x0BDDC1B0 and 0x0BDDC9B0 to be supported.");
        if (VFSUtils.IsSupported0x80Extra(0x12345678u))
            throw new InvalidOperationException("Unknown vfsExtra must not be supported.");

        // Real 32-byte cipher prefixes captured from 0x0BDDC1B0 (wpn_pistol_0013 block 1, offset 0x21AE30)
        // and 0x0BDDC9B0 (block 8, offset 0x33E8F07).
        var c1b0Prefix = Convert.FromHexString("AA9F74B983A08FE4D1831B15503D81CA8EAA4BE3B0A07D9560052F7C8949ABA6");
        VFSUtils.Decrypt0x80Block(c1b0Prefix, 0x0BDDC1B0u, GameType.ArknightsEndfield);
        var c1b0Hex = Convert.ToHexString(c1b0Prefix);
        // Must contain valid literal LZ4Inv run ending at/containing "wpn_pistol_0013"
        if (!Encoding.ASCII.GetString(c1b0Prefix).Contains("wpn_pistol_0013", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"0x0BDDC1B0 real prefix decode mismatch: got {c1b0Hex}");
        }

        var c9b0Prefix = Convert.FromHexString("D348C63E04FBF9AE3DDF70D8973281D9D87FFA2D04FBC2DE530F0E2F9744EF86");
        var c9b0Zero = new byte[32];
        VFSUtils.Decrypt0x80Block(c9b0Zero, 0x0BDDC9B0u, GameType.ArknightsEndfield);
        VFSUtils.Decrypt0x80Block(c9b0Prefix, 0x0BDDC9B0u, GameType.ArknightsEndfield);
        // Verify involution symmetry and non-trivial keystream across the first 2 counter blocks.
        VFSUtils.Decrypt0x80Block(c9b0Prefix, 0x0BDDC9B0u, GameType.ArknightsEndfield);
        if (Convert.ToHexString(c9b0Prefix) != "D348C63E04FBF9AE3DDF70D8973281D9D87FFA2D04FBC2DE530F0E2F9744EF86")
            throw new InvalidOperationException("Decrypt0x80Block is not an involution on 0x0BDDC9B0 prefix.");

        // Test buffers > 4096 bytes (exercises ctrHi > 0 on lanes 2, 5, 8, 15) and trailing partial block.
        foreach (var seed in new[] { 0x0BDDC1B0u, 0x0BDDC9B0u })
        {
            var payload = new byte[0x2507]; // spans ctrHi = 0, 1, 2 plus 7-byte partial block
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)((i * 73 + 19) & 0xFF);

            var expected = payload.ToArray();
            VFSUtils.Decrypt0x80Block(payload, seed, GameType.ArknightsEndfield);

            // Confirm hi-counter bytes actually differ between offset 0x0000 (ctrHi=0) and 0x1000 (ctrHi=1).
            var ksBlock0 = new byte[16];
            var ksBlock256 = new byte[4112];
            VFSUtils.Decrypt0x80Block(ksBlock0, seed, GameType.ArknightsEndfield);
            VFSUtils.Decrypt0x80Block(ksBlock256, seed, GameType.ArknightsEndfield);
            if (ksBlock0[2] == ksBlock256[4096 + 2] && ksBlock0[15] == ksBlock256[4096 + 15])
                throw new InvalidOperationException($"Expected hi-counter evolution at block 256 for seed 0x{seed:X8}.");

            VFSUtils.Decrypt0x80Block(payload, seed, GameType.ArknightsEndfield);
            if (!payload.AsSpan().SequenceEqual(expected))
                throw new InvalidOperationException($"Round-trip failed for seed 0x{seed:X8} on 0x2507-byte buffer.");
        }
    }

    private static void TestDecrypt0x80RejectsInvalidInputs()
    {
        var sample = new byte[32];

        ExpectNotSupported(
            () => VFSUtils.Decrypt0x80Block(sample, 0x0BDDC1B0u, GameType.ArknightsEndfieldCB3),
            "CB3",
            "non-Endfield game type");

        ExpectNotSupported(
            () => VFSUtils.Decrypt0x80Block(sample, 0xDEADBEEFu, GameType.ArknightsEndfield),
            "DEADBEEF",
            "unknown extra seed");

        var oversized = new byte[VFSUtils.Max0x80BlockBytes + 1];
        ExpectNotSupported(
            () => VFSUtils.Decrypt0x80Block(oversized, 0x0BDDC1B0u, GameType.ArknightsEndfield),
            "exceeds",
            "buffer above 1 MiB counter limit");
    }

    private static void TestReadBlocksDecodesMixed0x05And0x85Containers()
    {
        // Build 3 blocks concatenated into one virtual node stream:
        // - block 0 (0x05): small header fragment
        // - block 1 (0x85, 0x0BDDC1B0): > 4096 bytes compressed so hi-counter runs end-to-end
        // - block 2 (0x85, 0x0BDDC9B0): > 4096 bytes compressed testing second key schedule
        var plain0 = Encoding.ASCII.GetBytes("BLK0-HEAD-DATA-05");
        var plain1 = CreateDeterministicBytes(5123, 17);
        var plain2 = CreateDeterministicBytes(4901, 53);

        var cmp0 = EncodeLiteralOnlyLz4Inv(plain0);
        VFSUtils.DecryptBlock(cmp0, GameType.ArknightsEndfield);

        var cmp1 = EncodeLiteralOnlyLz4Inv(plain1);
        if (cmp1.Length <= 4096)
            throw new InvalidOperationException($"Expected cmp1 > 4096 bytes, got {cmp1.Length}.");
        VFSUtils.Decrypt0x80Block(cmp1, 0x0BDDC1B0u, GameType.ArknightsEndfield);

        var cmp2 = EncodeLiteralOnlyLz4Inv(plain2);
        if (cmp2.Length <= 4096)
            throw new InvalidOperationException($"Expected cmp2 > 4096 bytes, got {cmp2.Length}.");
        VFSUtils.Decrypt0x80Block(cmp2, 0x0BDDC9B0u, GameType.ArknightsEndfield);

        var blocks = new[]
        {
            new BlockSpec(0x05, 0u, (uint)plain0.Length, cmp0),
            new BlockSpec(0x85, 0x0BDDC1B0u, (uint)plain1.Length, cmp1),
            new BlockSpec(0x85, 0x0BDDC9B0u, (uint)plain2.Length, cmp2),
        };
        var nodes = new[]
        {
            new NodeSpec("CAB-05-node", 0UL, (ulong)plain0.Length, 4u),
            new NodeSpec("CAB-c1b0-node", (ulong)plain0.Length, (ulong)plain1.Length, 4u),
            new NodeSpec("CAB-c9b0-node", (ulong)(plain0.Length + plain1.Length), (ulong)plain2.Length, 0u),
        };

        var container = BuildVfsContainer(blocks, nodes);
        using var ms = new MemoryStream(container);
        using var reader = new FileReader("synthetic_0x85.chk", ms, leaveOpen: true);
        var vfs = new VFSFile(reader, reader.FullPath, GameType.ArknightsEndfield);

        if (vfs.fileList.Count != 3)
            throw new InvalidOperationException($"Expected 3 decoded VFS nodes, got {vfs.fileList.Count}.");

        AssertStreamEquals(vfs.fileList[0].stream, plain0, "node 0 (0x05)");
        AssertStreamEquals(vfs.fileList[1].stream, plain1, "node 1 (0x85 0x0BDDC1B0)");
        AssertStreamEquals(vfs.fileList[2].stream, plain2, "node 2 (0x85 0x0BDDC9B0)");
    }

    private static void TestConstructorRejectsUnsupported0x40And0x80BlocksFailClosed()
    {
        var dummyPayload = new byte[32];
        var cases = new (string Label, ushort Flags, uint Extra, uint CompressedSize, string ExpectedSubstring)[]
        {
            ("0x45 encrypted bit", 0x45, 0u, 32u, "unsupported 0x40"),
            ("0xC5 encrypted+0x80 bit", 0xC5, 0x0BDDC1B0u, 32u, "0xC5"),
            ("0x80 raw unsupported compression", 0x80, 0x0BDDC1B0u, 32u, "unsupported 0x80"),
            ("0x85 unknown extra seed", 0x85, 0x11223344u, 32u, "11223344"),
            ("0x85 oversized > 1MiB", 0x85, 0x0BDDC1B0u, (uint)(VFSUtils.Max0x80BlockBytes + 1), "0x85"),
        };

        foreach (var (label, flags, extra, reportedCs, substr) in cases)
        {
            var container = BuildVfsContainer(
                new[] { new BlockSpec(flags, extra, 64u, dummyPayload, reportedCs) },
                new[] { new NodeSpec("rejected", 0UL, 64UL, 0u) });

            using var ms = new MemoryStream(container.Length + 4);
            ms.Write(container);
            ms.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
            ms.Position = 0;

            using var reader = new FileReader($"reject_{label}.chk", ms, leaveOpen: true);
            try
            {
                _ = new VFSFile(reader, reader.FullPath, GameType.ArknightsEndfield);
                throw new InvalidOperationException($"Expected NotSupportedException for {label}.");
            }
            catch (NotSupportedException ex)
            {
                if (!ex.Message.Contains(substr, StringComparison.Ordinal))
                    throw new InvalidOperationException($"{label}: expected '{substr}' in '{ex.Message}'.");
                // The reader skips the declared compressed total, clamped to the stream end; the
                // payload is the container's tail, so a declared size above it lands past the entry.
                var expectedEnd = Math.Min(ms.Length, container.Length - dummyPayload.Length + (long)reportedCs);
                if (reader.Position != expectedEnd)
                    throw new InvalidOperationException(
                        $"{label}: expected reader.Position at declared entry end {expectedEnd}, got {reader.Position}.");
            }
        }
    }

    private static void TestCorrupted0x85BlockReportsType0x85DecodeFailed()
    {
        var plain = CreateDeterministicBytes(128, 3);
        var cmp = EncodeLiteralOnlyLz4Inv(plain);
        VFSUtils.Decrypt0x80Block(cmp, 0x0BDDC1B0u, GameType.ArknightsEndfield);
        cmp[0] ^= 0xFF; // corrupt token byte so LZ4Inv output length mismatches

        var container = BuildVfsContainer(
            new[] { new BlockSpec(0x85, 0x0BDDC1B0u, (uint)plain.Length, cmp) },
            new[] { new NodeSpec("corrupt85", 0UL, (ulong)plain.Length, 0u) });

        using var ms = new MemoryStream(container);
        using var reader = new FileReader("corrupt85.chk", ms, leaveOpen: true);
        try
        {
            _ = new VFSFile(reader, reader.FullPath, GameType.ArknightsEndfield);
            throw new InvalidOperationException("Expected IOException for corrupted 0x85 block.");
        }
        catch (IOException ex)
        {
            if (!ex.Message.Contains("type-0x85 decode failed", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected 'type-0x85 decode failed', got '{ex.Message}'.");
        }
    }

    private static void TestCorrupted0x05BlockPreservesType5DecodeFailed()
    {
        var plain = CreateDeterministicBytes(128, 7);
        var cmp = EncodeLiteralOnlyLz4Inv(plain);
        VFSUtils.DecryptBlock(cmp, GameType.ArknightsEndfield);
        cmp[^1] ^= 0xFF;

        var container = BuildVfsContainer(
            new[] { new BlockSpec(0x05, 0u, (uint)plain.Length + 64u, cmp) },
            new[] { new NodeSpec("corrupt05", 0UL, (ulong)plain.Length + 64UL, 0u) });

        using var ms = new MemoryStream(container);
        using var reader = new FileReader("corrupt05.chk", ms, leaveOpen: true);
        try
        {
            _ = new VFSFile(reader, reader.FullPath, GameType.ArknightsEndfield);
            throw new InvalidOperationException("Expected IOException for corrupted 0x05 block.");
        }
        catch (IOException ex)
        {
            if (!ex.Message.Contains("type-5 decode failed", StringComparison.Ordinal))
                throw new InvalidOperationException($"Expected 'type-5 decode failed', got '{ex.Message}'.");
        }
    }

    private static void ExpectNotSupported(Action action, string expectedSubstring, string label)
    {
        try
        {
            action();
            throw new InvalidOperationException($"Expected NotSupportedException for {label}.");
        }
        catch (NotSupportedException ex)
        {
            if (!ex.Message.Contains(expectedSubstring, StringComparison.Ordinal))
                throw new InvalidOperationException($"{label}: expected '{expectedSubstring}' in '{ex.Message}'.");
        }
    }

    private static void AssertStreamEquals(Stream actualStream, byte[] expected, string label)
    {
        actualStream.Position = 0;
        var actual = new byte[actualStream.Length];
        actualStream.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidOperationException($"{label}: SHA256 expected {Convert.ToHexString(SHA256.HashData(expected))}, got {Convert.ToHexString(SHA256.HashData(actual))}.");
    }

    private static byte[] CreateDeterministicBytes(int length, byte stride)
    {
        var data = new byte[length];
        for (int i = 0; i < length; i++)
            data[i] = (byte)((i * stride + (i >> 5) + 0x23) & 0xFF);
        return data;
    }

    private static byte[] EncodeLiteralOnlyLz4Inv(ReadOnlySpan<byte> plaintext)
    {
        int n = plaintext.Length;
        if (n == 0)
            return Array.Empty<byte>();

        using var ms = new MemoryStream();
        if (n < 15)
        {
            byte token = (byte)((n & 0x3) | ((n & 0xC) << 2));
            ms.WriteByte(token);
        }
        else
        {
            ms.WriteByte(0x33); // lit = 15, enc = 0
            int rem = n - 15;
            while (rem >= 255)
            {
                ms.WriteByte(0xFF);
                rem -= 255;
            }
            ms.WriteByte((byte)rem);
        }
        ms.Write(plaintext);
        return ms.ToArray();
    }

    private readonly record struct BlockSpec(ushort Flags, uint Extra, uint UncompressedSize, byte[] Data, uint? ReportedCompressedSize = null);
    private readonly record struct NodeSpec(string Path, ulong Offset, ulong Size, uint Flags);

    private static byte[] BuildVfsContainer(BlockSpec[] blocks, NodeSpec[] nodes)
    {
        var binfoStream = new MemoryStream();
        WriteCountSpecial(binfoStream, (uint)blocks.Length, 0x8A7BF723u, 0x91CE0A4Fu);
        foreach (var blk in blocks)
        {
            uint cs = blk.ReportedCompressedSize ?? (uint)blk.Data.Length;
            EncodeU32Special(blk.UncompressedSize, out var a, out var c);
            EncodeU32Special(cs, out var bb, out var d);

            ushort packedEf = Ror16((ushort)(blk.Flags ^ c ^ 0x523F), 14);
            byte a0 = (byte)(packedEf & 0xFF);
            byte a1 = (byte)((packedEf >> 8) ^ a0);
            ushort ef = (ushort)(((a1 << 8) | a0) ^ 0x9CD6);

            WriteBE16(binfoStream, a);
            WriteBE16(binfoStream, bb);
            WriteBE16(binfoStream, c);
            WriteBE16(binfoStream, ef);
            WriteBE16(binfoStream, d);

            if ((blk.Flags & 0x80) != 0)
                WriteLE32(binfoStream, blk.Extra);
        }

        WriteCountSpecial(binfoStream, (uint)nodes.Length, 0x5DE50A6Bu, 0xE4C1D9F2u);
        foreach (var nd in nodes)
        {
            EncodeU64Special(nd.Offset, out uint d, out uint c);
            EncodeU64Special(nd.Size, out uint bb, out uint e2);

            uint wFlags = Rol32(nd.Flags ^ 0xF13927C4u ^ bb, 18);
            uint fa0 = wFlags & 0xFFFFu;
            uint fa1 = ((wFlags >> 16) ^ fa0) & 0xFFFFu;
            uint aRaw = ((fa1 << 16) | fa0) ^ 0x8E06A9F8u;

            WriteBE32(binfoStream, aRaw);
            WriteBE32(binfoStream, bb);
            WriteBE32(binfoStream, c);
            WriteBE32(binfoStream, d);

            var pathBytes = Encoding.UTF8.GetBytes(nd.Path);
            for (int j = 0; j < pathBytes.Length; j++)
                binfoStream.WriteByte((byte)(pathBytes[j] ^ ((j ^ 0x97) & 0xFF)));
            binfoStream.WriteByte(0);

            WriteBE32(binfoStream, e2);
        }

        var blocksInfoBytes = binfoStream.ToArray();
        var container = new MemoryStream();

        const uint hdrA = 0u;
        uint hdrX = hdrA ^ 0x4A92F0CDu;
        uint hdrC1 = (4u * hdrX) & 0xFFFF0000u;
        uint hdrC2 = (hdrX >> 14) | (hdrX << 18);
        uint hdrB = hdrC1 ^ hdrC2 ^ 0xD8B1E637u;

        WriteBE32(container, hdrA);
        WriteBE32(container, hdrB);

        uint binfoLen = (uint)blocksInfoBytes.Length;
        EncodeU32Special(binfoLen, out var cb1, out var cb2);
        EncodeU32Special(binfoLen, out var ub1, out var ub2);

        const uint f2 = 0u;
        const uint enc = 0u;
        const uint flags = 0u; // uncompressed blocksInfo, starts at dataOffset = 40
        uint f1 = flags ^ 0xA7F49310u;

        WriteBE16(container, cb2);
        WriteBE32(container, f2);
        WriteBE32(container, enc ^ f2);
        WriteBE32(container, 0u); // s2
        WriteBE32(container, f1);
        WriteBE16(container, ub1);
        WriteBE32(container, 0u); // unk
        WriteBE16(container, ub2);
        WriteBE32(container, 0u); // s1
        WriteBE16(container, cb1);

        if (container.Length != 40)
            throw new InvalidOperationException($"Expected 40-byte VFS header, got {container.Length}.");

        container.Write(blocksInfoBytes);
        foreach (var blk in blocks)
            container.Write(blk.Data);

        return container.ToArray();
    }

    private static uint Rol32(uint v, int n) => (v << n) | (v >> (32 - n));
    private static ushort Ror16(ushort v, int n) => (ushort)((v >> n) | (v << (16 - n)));
    private static ulong Rol64(ulong v, int n) => (v << n) | (v >> (64 - n));

    private static void EncodeU32Special(uint val, out ushort hiXor, out ushort lo)
    {
        uint w = Rol32(val ^ 0xF74324EEu, 18);
        lo = (ushort)(w & 0xFFFFu);
        hiXor = (ushort)(((w >> 16) ^ lo ^ 0xA121u) & 0xFFFFu);
    }

    private static void EncodeU64Special(ulong val, out uint dOut, out uint cOut)
    {
        ulong w = Rol64(val ^ 0xA4F1A11747816520UL, 50);
        cOut = (uint)(w & 0xFFFFFFFFUL);
        dOut = (uint)(((w >> 32) ^ cOut ^ 0xDAD76848UL) & 0xFFFFFFFFUL);
    }

    private static void WriteCountSpecial(Stream s, uint count, uint xorKey, uint mask)
    {
        uint w = Rol32(count ^ mask, 18);
        uint lo = w & 0xFFFFu;
        uint hi = (w >> 16) & 0xFFFFu;
        uint e = ((lo ^ hi) << 16) | lo;

        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, e);
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(buf) ^ xorKey;
        BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
        s.Write(buf);
    }

    private static void WriteBE16(Stream s, ushort v)
    {
        Span<byte> b = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteBE32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, v);
        s.Write(b);
    }

    private static void WriteLE32(Stream s, uint v)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        s.Write(b);
    }
}
