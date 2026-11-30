using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;

namespace AnimeStudio
{
    internal class VFSUtils
    {
        public static bool IsValidHeader(FileReader reader, GameType game)
        {
            int originalPosition = (int)reader.Position;
            EndianType originalEndian = reader.Endian;
            reader.Endian = EndianType.BigEndian;

            var a = reader.ReadUInt32();
            var b = reader.ReadUInt32();

            uint c1 = 0, c2 = 0, c3 = 0;

            switch (game)
            {
                case GameType.ArknightsEndfield:
                    c1 = 4 * (a ^ 0x4A92F0CD) & 0xFFFF0000;
                    c2 = BitOperations.RotateRight(a ^ 0x4A92F0CD, 14);
                    c3 = c1 ^ c2 ^ 0xD8B1E637;
                    break;
                case GameType.ArknightsEndfieldCB3:
                    c1 = ((a ^ 0x91A64750) >> 3) ^ ((a ^ 0x91A64750) << 29);
                    c2 = (c1 << 16) ^ 0xD5F9BECC;
                    c3 = (c1 ^ c2) & 0xFFFFFFFF;
                    break;
            }

            reader.Endian = originalEndian;
            reader.Position = (uint)originalPosition;

            return b == c3;
        }

        public static BundleFile.Header ReadHeader(FileReader reader, GameType game)
        {
            var Header = new BundleFile.Header
            {
                signature = "UnityFS",
                version = 6,
                unityVersion = "5.x.x",
                unityRevision = "2021.3.3f5",
            };

            // values
            ushort compressedBlocksInfoSize1 = 0, compressedBlocksInfoSize2 = 0;
            ushort uncompressedBlocksInfoSize1 = 0, uncompressedBlocksInfoSize2 = 0;
            uint flags1 = 0, flags2 = 0;
            uint encFlags = 0;
            uint size1 = 0, size2 = 0;

            switch (game)
            {
                case GameType.ArknightsEndfield:
                    compressedBlocksInfoSize2 = reader.ReadUInt16();
                    flags2 = reader.ReadUInt32();
                    encFlags = reader.ReadUInt32();
                    size2 = reader.ReadUInt32();
                    flags1 = reader.ReadUInt32();
                    uncompressedBlocksInfoSize1 = reader.ReadUInt16();
                    reader.ReadUInt32(); // unknown
                    uncompressedBlocksInfoSize2 = reader.ReadUInt16();
                    size1 = reader.ReadUInt32();
                    compressedBlocksInfoSize1 = reader.ReadUInt16();
                    reader.ReadByte(); // unknown
                    break;
                case GameType.ArknightsEndfieldCB3:
                    flags1 = reader.ReadUInt32();
                    uncompressedBlocksInfoSize1 = reader.ReadUInt16();
                    compressedBlocksInfoSize1 = reader.ReadUInt16();
                    reader.ReadUInt32(); // unknown
                    uncompressedBlocksInfoSize2 = reader.ReadUInt16();
                    encFlags = reader.ReadUInt32();
                    size1 = reader.ReadUInt32();
                    compressedBlocksInfoSize2 = reader.ReadUInt16();
                    flags2 = reader.ReadUInt32();
                    size2 = reader.ReadUInt32();
                    break;
            }

            // descramble
            uint compressedBlocksInfoSize = 0, uncompressedBlocksInfoSize = 0, flags = 0;
            ulong size = 0;

            switch (game)
            {
                case GameType.ArknightsEndfield:
                    compressedBlocksInfoSize = BitConcat((ushort)(compressedBlocksInfoSize1 ^ compressedBlocksInfoSize2 ^ 0xA121), compressedBlocksInfoSize2);
                    compressedBlocksInfoSize = BitOperations.RotateRight(compressedBlocksInfoSize, 18) ^ 0xF74324EE;

                    uncompressedBlocksInfoSize = BitConcat((ushort)(uncompressedBlocksInfoSize1 ^ uncompressedBlocksInfoSize2 ^ 0xA121), uncompressedBlocksInfoSize2);
                    uncompressedBlocksInfoSize = BitOperations.RotateRight(uncompressedBlocksInfoSize, 18) ^ 0xF74324EE;

                    size = BitConcat(size1 ^ size2 ^ 0xDAD76848, size2);
                    size = (BitOperations.RotateRight(size, 18)) ^ 0xA4F1A11747816520UL;

                    encFlags ^= flags2;
                    flags = flags1 ^ flags2 ^ 0xA7F49310;
                    break;
                case GameType.ArknightsEndfieldCB3:
                    compressedBlocksInfoSize = BitConcat((ushort)(compressedBlocksInfoSize1 ^ compressedBlocksInfoSize2 ^ 0xE114), compressedBlocksInfoSize2);
                    compressedBlocksInfoSize = BitOperations.RotateLeft(compressedBlocksInfoSize, 3) ^ 0x5ADA4ABA;

                    uncompressedBlocksInfoSize = BitConcat((ushort)(uncompressedBlocksInfoSize1 ^ uncompressedBlocksInfoSize2 ^ 0xE114), uncompressedBlocksInfoSize2);
                    uncompressedBlocksInfoSize = BitOperations.RotateLeft(uncompressedBlocksInfoSize, 3) ^ 0x5ADA4ABA;

                    size = BitConcat(size1 ^ size2 ^ 0x342D983F, size2);
                    size = (BitOperations.RotateLeft(size, 3)) ^ 0x5B4FA98A430D0E62UL;

                    encFlags ^= flags2;
                    flags = flags1 ^ flags2 ^ 0x98B806A4;
                    break;
            }

            //
            Header.compressedBlocksInfoSize = compressedBlocksInfoSize;
            Header.uncompressedBlocksInfoSize = uncompressedBlocksInfoSize;
            Header.size = (uint)size;
            Header.flags = (ArchiveFlags)flags;
            Header.encFlags = encFlags;

            return Header;
        }

        public static List<BundleFile.StorageBlock> ReadBlocksInfos(EndianBinaryReader reader, GameType game)
        {
            uint encCount = 0;

            switch (game)
            {
                case GameType.ArknightsEndfield:
                    var originalEndian = reader.Endian;
                    reader.Endian = EndianType.LittleEndian;
                    encCount = BinaryPrimitives.ReverseEndianness(reader.ReadUInt32() ^ 0x8A7BF723);
                    reader.Endian = originalEndian;
                    break;
                case GameType.ArknightsEndfieldCB3:
                    encCount = reader.ReadUInt32() ^ 0xF6825038;
                    break;
            }

            var low = (ushort)encCount;
            var high = (ushort)(encCount >> 16);

            var blocksCount = BitConcat((ushort)(low ^ high), low);
            switch (game)
            {
                case GameType.ArknightsEndfield:
                    blocksCount = BitOperations.RotateRight(blocksCount, 18) ^ 0x91CE0A4F;
                    break;
                case GameType.ArknightsEndfieldCB3:
                    blocksCount = BitOperations.RotateLeft(blocksCount, 3) ^ 0x5F23A227;
                    break;
            }

            Logger.Verbose($"Blocks Count: {blocksCount}");
            if (blocksCount > (ulong)reader.Remaining / 10)
            {
                throw new InvalidDataException(
                    $"VFS block count {blocksCount} exceeds remaining block-info bytes {reader.Remaining}."
                );
            }

            List<BundleFile.StorageBlock> blocks = new();

            for (int i = 0; i < blocksCount; i++)
            {
                ushort a = 0, b = 0, c = 0, d = 0, encFlags = 0;

                switch (game)
                {
                    case GameType.ArknightsEndfield:
                        a = reader.ReadUInt16();
                        b = reader.ReadUInt16();
                        c = reader.ReadUInt16();
                        encFlags = (ushort)(reader.ReadUInt16() ^ 0x9CD6);
                        d = reader.ReadUInt16();
                        break;
                    case GameType.ArknightsEndfieldCB3:
                        encFlags = (ushort)(reader.ReadUInt16() ^ 0xAFEBU);
                        a = reader.ReadUInt16();
                        b = reader.ReadUInt16();
                        c = reader.ReadUInt16();
                        d = reader.ReadUInt16();
                        break;
                }

                var a0 = (byte)encFlags;
                var a1 = (byte)(encFlags >> 8);

                ushort flags = 0;
                uint uncompressedSize = 0, compressedSize = 0;

                switch (game)
                {
                    case GameType.ArknightsEndfield:
                        flags = BitConcat((byte)(a0 ^ a1), a0);
                        flags = (ushort)(c ^ RotateLeft(flags, 14) ^ 0x523F);

                        uncompressedSize = BitConcat((ushort)(a ^ c ^ 0xA121), c);
                        uncompressedSize = BitOperations.RotateRight(uncompressedSize, 18) ^ 0xF74324EE;

                        compressedSize = BitConcat((ushort)(b ^ d ^ 0xA121), d);
                        compressedSize = BitOperations.RotateRight(compressedSize, 18) ^ 0xF74324EE;
                        break;
                    case GameType.ArknightsEndfieldCB3:
                        flags = BitConcat((byte)(a0 ^ a1), a0);
                        flags = (ushort)(b ^ RotateLeft(flags, 3) ^ 0xB7AF);

                        uncompressedSize = BitConcat((ushort)(c ^ b ^ 0xE114), b);
                        uncompressedSize = BitOperations.RotateLeft(uncompressedSize, 3) ^ 0x5ADA4ABA;

                        compressedSize = BitConcat((ushort)(d ^ a ^ 0xE114), a);
                        compressedSize = BitOperations.RotateLeft(compressedSize, 3) ^ 0x5ADA4ABA;
                        break;
                }

                // Records whose flags carry 0x80 append four more bytes (seen from the 2026-11 client on).
                // The value is little-endian (0x0BDDC1B0 / 0x0BDDC9B0) even though the surrounding
                // fields go through the big-endian reader, so it is decoded explicitly.
                uint extra = 0;
                if (game == GameType.ArknightsEndfield && (flags & 0x80) != 0)
                {
                    extra = BinaryPrimitives.ReadUInt32LittleEndian(reader.ReadBytes(4));
                }

                blocks.Add(new BundleFile.StorageBlock
                {
                    flags = (StorageBlockFlags)flags,
                    uncompressedSize = uncompressedSize,
                    compressedSize = compressedSize,
                    vfsExtra = extra,
                });

                Logger.Verbose($"Block {i} Info: {blocks[i]}");
            }

            return blocks;
        }

        public static List<BundleFile.Node> ReadDirectoryInfos(EndianBinaryReader reader, GameType game)
        {
            uint encCount = 0;

            switch (game)
            {
                case GameType.ArknightsEndfield:
                    var originalEndian = reader.Endian;
                    reader.Endian = EndianType.LittleEndian;
                    encCount = BinaryPrimitives.ReverseEndianness(reader.ReadUInt32() ^ 0x5DE50A6B);
                    reader.Endian = originalEndian;
                    break;
                case GameType.ArknightsEndfieldCB3:
                    encCount = reader.ReadUInt32() ^ 0xA9535111;
                    break;
            }

            var low = (ushort)encCount;
            var high = (ushort)(encCount >> 16);

            var nodesCount = BitConcat((ushort)(low ^ high), low);
            switch (game)
            {
                case GameType.ArknightsEndfield:
                    nodesCount = BitOperations.RotateRight(nodesCount, 18) ^ 0xE4C1D9F2;
                    break;
                case GameType.ArknightsEndfieldCB3:
                    nodesCount = BitOperations.RotateLeft(nodesCount, 3) ^ 0xAF807AFC;
                    break;
            }

            Logger.Verbose($"Nodes Count: {nodesCount}");
            if (nodesCount > (ulong)reader.Remaining / 21)
            {
                throw new InvalidDataException(
                    $"VFS node count {nodesCount} exceeds remaining block-info bytes {reader.Remaining}."
                );
            }

            List<BundleFile.Node> nodes = new();

            for (int i = 0; i < nodesCount; i++)
            {
                uint a = 0, b = 0, c = 0, d = 0, e = 0;

                switch (game)
                {
                    case GameType.ArknightsEndfield:
                        a = reader.ReadUInt32() ^ 0x8E06A9F8;
                        b = reader.ReadUInt32();
                        c = reader.ReadUInt32();
                        d = reader.ReadUInt32();
                        break;
                    case GameType.ArknightsEndfieldCB3:
                        a = reader.ReadUInt32();
                        b = reader.ReadUInt32();
                        c = reader.ReadUInt32();
                        break;
                }

                var name = ReadDirectoryNodeName(reader, game, i);

                switch (game)
                {
                    case GameType.ArknightsEndfield:
                        e = reader.ReadUInt32();
                        break;
                    case GameType.ArknightsEndfieldCB3:
                        d = reader.ReadUInt32() ^ 0xE4A15748;
                        e = reader.ReadUInt32();
                        break;
                }

                uint flags = 0;
                ulong offset = 0, size = 0;

                switch (game)
                {
                    case GameType.ArknightsEndfield:
                        var a0 = (ushort)a;
                        var a1 = (ushort)(a >> 16);

                        flags = BitConcat((ushort)(a1 ^ a0), a0);
                        flags = BitOperations.RotateRight(flags, 18) ^ 0xF13927C4 ^ b;

                        offset = BitConcat(d ^ c ^ 0xDAD76848, c);
                        offset = BitOperations.RotateLeft(offset, 14) ^ 0xA4F1A11747816520UL;

                        size = BitConcat(b ^ e ^ 0xDAD76848, e);
                        size = BitOperations.RotateLeft(size, 14) ^ 0xA4F1A11747816520UL;
                        break;
                    case GameType.ArknightsEndfieldCB3:
                        var d0 = (ushort)d;
                        var d1 = (ushort)(d >> 16);

                        flags = BitConcat((ushort)(d1 ^ d0), d0);
                        flags = BitOperations.RotateLeft(flags, 3) ^ 0x54D7A374 ^ b;

                        offset = BitConcat(c ^ a ^ 0x342D983F, a);
                        offset = BitOperations.RotateLeft(offset, 3) ^ 0x5B4FA98A430D0E62UL;

                        size = BitConcat(e ^ b ^ 0x342D983F, b);
                        size = BitOperations.RotateLeft(size, 3) ^ 0x5B4FA98A430D0E62UL;
                        break;
                }

                nodes.Add(new BundleFile.Node
                {
                    path = name,
                    flags = flags,
                    offset = (long)offset,
                    size = (long)size,
                });

                Logger.Verbose($"Node {i} Info: {nodes[i]}");
            }

            return nodes;
        }

        internal static string ReadDirectoryNodeName(EndianBinaryReader reader, GameType game, int nodeIndex)
        {
            const int maxEncodedNameBytes = 64;
            var bytes = new List<byte>();
            var terminated = false;
            while (reader.Remaining > 0 && bytes.Count < maxEncodedNameBytes)
            {
                var value = reader.ReadByte();
                if (value == 0)
                {
                    terminated = true;
                    break;
                }
                bytes.Add(value);
            }

            if (!terminated)
            {
                throw new InvalidDataException(
                    $"VFS node {nodeIndex} name is not null-terminated within " +
                    $"{maxEncodedNameBytes} bytes; encodedLength={bytes.Count}, remaining={reader.Remaining}."
                );
            }

            switch (game)
            {
                case GameType.ArknightsEndfield:
                    for (int index = 0; index < bytes.Count; index++)
                    {
                        bytes[index] ^= (byte)((index ^ 0x97) & 0xFF);
                    }
                    return Encoding.ASCII.GetString(bytes.ToArray());
                case GameType.ArknightsEndfieldCB3:
                    return new string(bytes.Select(value => (char)(value ^ 0xAC)).ToArray());
                default:
                    throw new InvalidDataException(
                        $"Unsupported game type {game} for VFS node {nodeIndex} name decoding."
                    );
            }
        }

        public static void DecryptBlock(Span<byte> buffer, GameType game)
        {
            switch (game)
            {
                case GameType.ArknightsEndfield:
                    VFSAES.InitKeys(CryptoHelper.VFSAESSBox, CryptoHelper.VFSAESKey, CryptoHelper.VFSAESIV, 0xF19AB7752CDD0196UL);
                    break;
                case GameType.ArknightsEndfieldCB3:
                    VFSAES.InitKeys(CryptoHelper.VFSCB3AESSBox, CryptoHelper.VFSCB3AESKey, CryptoHelper.VFSCB3AESIV, 0xDEA1BEEF2AF3BA0EUL);
                    break;
            }

            if (buffer.Length <= 256)
            {
                var dec = VFSAES.Decrypt(buffer.ToArray());
                dec.CopyTo(buffer);
            } else
            {
                var numBlocksFloor = buffer.Length / 16;
                var step = (int)(256 / numBlocksFloor);

                if (numBlocksFloor > 256)
                    step = 1;

                Span<byte> decBuffer = new byte[256];

                for (int i = 0; i < Math.Min(numBlocksFloor, 256); i++)
                    buffer.Slice(i * 16, step).CopyTo(decBuffer.Slice((int)(i * step), step));

                decBuffer = VFSAES.Decrypt(decBuffer.ToArray());

                for (int i = 0; i < Math.Min(numBlocksFloor, 256); i++)
                    decBuffer.Slice(i * step, step).CopyTo(buffer.Slice((int)(i * 16), step));
            }
        }

        public const int Max0x80BlockBytes = 0x100000;

        private readonly record struct CounterLaneRule(byte Lane, byte Multiplier, byte InnerKey, byte InnerXor, byte OuterXor);

        private sealed class Vfs0x80SeedSchedule
        {
            public readonly byte[] FixedMask;
            public readonly byte[] LoLut;
            public readonly byte[] HiLut;

            public Vfs0x80SeedSchedule(
                byte[] fixedMask16,
                CounterLaneRule[] loRules,
                CounterLaneRule[] hiRules)
            {
                FixedMask = fixedMask16;
                LoLut = BuildLaneLut(loRules);
                HiLut = BuildLaneLut(hiRules);
            }

            private static byte[] BuildLaneLut(CounterLaneRule[] rules)
            {
                var sbox = CryptoHelper.VFSAESSBox;
                var lut = new byte[rules.Length * 256];
                for (int r = 0; r < rules.Length; r++)
                {
                    var rule = rules[r];
                    int rowOffset = r * 256;
                    for (int ctr = 0; ctr < 256; ctr++)
                    {
                        byte inner = sbox[ctr ^ rule.InnerKey];
                        byte mixed = GfMul(inner, rule.Multiplier);
                        lut[rowOffset + ctr] = (byte)(sbox[mixed ^ rule.InnerXor] ^ rule.OuterXor);
                    }
                }
                return lut;
            }
        }

        private static readonly Dictionary<uint, Vfs0x80SeedSchedule> Vfs0x80Schedules = new()
        {
            [0x0BDDC1B0u] = new Vfs0x80SeedSchedule(
                // Constant lanes {0,1,4,7,10,11,13,14}; dynamic lanes {2,3,5,6,8,9,12,15} are overwritten per 16-byte block.
                new byte[16] { 0xD1, 0x9A, 0x00, 0x00, 0x83, 0x00, 0x00, 0x94, 0x00, 0x00, 0x6B, 0x7C, 0x00, 0x49, 0xEE, 0x00 },
                new[]
                {
                    new CounterLaneRule(3,  3, 0xF6, 0xF9, 0x82),
                    new CounterLaneRule(6,  1, 0xF6, 0x5B, 0x46),
                    new CounterLaneRule(9,  1, 0xF6, 0x2E, 0x6F),
                    new CounterLaneRule(12, 2, 0xF6, 0x5E, 0x83),
                },
                new[]
                {
                    new CounterLaneRule(2,  1, 0xF7, 0xCD, 0x27),
                    new CounterLaneRule(5,  2, 0xF7, 0x4B, 0x0B),
                    new CounterLaneRule(8,  3, 0xF7, 0xDB, 0x20),
                    new CounterLaneRule(15, 1, 0xF7, 0xF8, 0xC8),
                }),
            [0x0BDDC9B0u] = new Vfs0x80SeedSchedule(
                new byte[16] { 0xE8, 0x4F, 0x00, 0x00, 0x04, 0x00, 0x00, 0xDE, 0x00, 0x00, 0x03, 0xAF, 0x00, 0x40, 0xE5, 0x00 },
                new[]
                {
                    new CounterLaneRule(3,  3, 0x03, 0x04, 0x71),
                    new CounterLaneRule(6,  1, 0x03, 0x53, 0x74),
                    new CounterLaneRule(9,  1, 0x03, 0xEF, 0xA0),
                    new CounterLaneRule(12, 2, 0x03, 0x5A, 0x02),
                },
                new[]
                {
                    new CounterLaneRule(2,  1, 0x39, 0xA2, 0x53),
                    new CounterLaneRule(5,  2, 0x39, 0x31, 0x4E),
                    new CounterLaneRule(8,  3, 0x39, 0x85, 0xDB),
                    new CounterLaneRule(15, 1, 0x39, 0x6C, 0x2B),
                }),
        };

        public static bool IsSupported0x80Extra(uint extra) => Vfs0x80Schedules.ContainsKey(extra);

        public static void Decrypt0x80Block(Span<byte> buffer, uint extra, GameType game)
        {
            if (game != GameType.ArknightsEndfield)
            {
                throw new NotSupportedException(
                    $"VFS 0x80 block decryption is only supported for {GameType.ArknightsEndfield}, got {game}.");
            }

            if (buffer.Length > Max0x80BlockBytes)
            {
                throw new NotSupportedException(
                    $"VFS 0x80 block length {buffer.Length} exceeds supported 2-byte counter limit ({Max0x80BlockBytes} bytes) for extra=0x{extra:X8}.");
            }

            if (!Vfs0x80Schedules.TryGetValue(extra, out var schedule))
            {
                throw new NotSupportedException($"Unsupported VFS 0x80 extra seed 0x{extra:X8}.");
            }

            Span<byte> keystream = stackalloc byte[16];
            schedule.FixedMask.CopyTo(keystream);

            int ctr = 0;
            int offset = 0;
            while (offset < buffer.Length)
            {
                int ctrLo = ctr & 0xFF;
                int ctrHi = (ctr >> 8) & 0xFF;

                keystream[3] = schedule.LoLut[0 * 256 + ctrLo];
                keystream[6] = schedule.LoLut[1 * 256 + ctrLo];
                keystream[9] = schedule.LoLut[2 * 256 + ctrLo];
                keystream[12] = schedule.LoLut[3 * 256 + ctrLo];

                keystream[2] = schedule.HiLut[0 * 256 + ctrHi];
                keystream[5] = schedule.HiLut[1 * 256 + ctrHi];
                keystream[8] = schedule.HiLut[2 * 256 + ctrHi];
                keystream[15] = schedule.HiLut[3 * 256 + ctrHi];

                int blockLen = Math.Min(16, buffer.Length - offset);
                for (int lane = 0; lane < blockLen; lane++)
                    buffer[offset + lane] ^= keystream[lane];

                offset += 16;
                ctr++;
            }
        }

        private static byte GfMul(byte value, byte multiplier) => multiplier switch
        {
            1 => value,
            2 => VFSAES.XTime(value),
            3 => (byte)(VFSAES.XTime(value) ^ value),
            _ => throw new ArgumentOutOfRangeException(nameof(multiplier), multiplier, "Unsupported AES MixColumns multiplier.")
        };

        private static ushort BitConcat(byte a, byte b) => (ushort)(((ushort)a << 8) | (ushort)b);
        private static uint BitConcat(ushort a, ushort b) => ((uint)a << 16) | (uint)b;
        private static ulong BitConcat(uint a, uint b) => ((ulong)a << 32) | (ulong)b;
        private static ushort RotateLeft(ushort value, int count) => (ushort)((value << count) | (value >> (16 - count)));
    }

    public static class VFSAES
    {
        // funky decrypt with cbc encrypt
        private static byte[] SBox;
        private static byte[] Key;
        private static byte[] IV;
        private static ulong XORKey;

        public static void InitKeys(byte[] VFSSBox, byte[] VFSKey, byte[] VFSIV, ulong VFSXORKey)
        {
            SBox = VFSSBox;
            Key = VFSKey;
            IV = VFSIV;
            XORKey = VFSXORKey;
        }

        public static byte[] Decrypt(byte[] ciphertext)
        {
            byte[] iv = IV;
            List<byte[]> blocks = new();
            byte[] previous = iv.ToArray();

            foreach (var ct in SplitBlocks(ciphertext))
            {
                // encrypt IV
                byte[] block = EncryptBlock(previous);
                // xor keystream with ciphertext
                byte[] pt = new byte[ct.Length];
                for (int i = 0; i < ct.Length; i++) pt[i] = (byte)(ct[i] ^ block[i]);
                blocks.Add(pt);
                // derive next IV
                byte[] nextIv = new byte[16];
                int count = 0;

                for (int i = 0; i < 16; i++)
                {
                    ulong shiftSrc = XORKey >> (count & 0x38);
                    byte temp = (byte)(block[i] ^ (31 * i) ^ (byte)shiftSrc);
                    count += 8;
                    temp = (byte)((((temp >> 5) | (8 * temp)) & 0xFF));
                    temp = SBox[temp];
                    nextIv[i] = temp;
                }
                // next IV
                previous = nextIv;
            }

            return blocks.SelectMany(b => b).ToArray();
        }

        private static byte[] EncryptBlock(byte[] plaintext)
        {
            List<byte[,]> keyMats = ExpandKey();
            int nRounds = 10;
            var state = BytesToMatrix(plaintext);

            AddRoundKey(state, keyMats[0]);

            for (int r = 1; r < nRounds; r++)
            {
                SubBytes(state);
                ShiftRows(state);
                MixColumns(state);
                AddRoundKey(state, keyMats[r]);
            }

            SubBytes(state);
            ShiftRows(state);
            AddRoundKey(state, keyMats[^1]);

            return MatrixToBytes(state);
        }

        // helpers
        private static IEnumerable<byte[]> SplitBlocks(byte[] msg, int blockSize = 16)
        {
            for (int i = 0; i < msg.Length; i += blockSize)
                yield return msg.Skip(i).Take(blockSize).ToArray();
        }

        private static void SubBytes(List<byte[]> s)
        {
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                    s[i][j] = SBox[s[i][j]];
        }

        private static void ShiftRows(List<byte[]> s)
        {
            (s[0][1], s[1][1], s[2][1], s[3][1]) = (s[1][1], s[2][1], s[3][1], s[0][1]);
            (s[0][2], s[1][2], s[2][2], s[3][2]) = (s[2][2], s[3][2], s[0][2], s[1][2]);
            (s[0][3], s[1][3], s[2][3], s[3][3]) = (s[3][3], s[0][3], s[1][3], s[2][3]);
        }

        private static void AddRoundKey(List<byte[]> s, byte[,] k)
        {
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                    s[i][j] ^= k[i, j];
        }

        internal static byte XTime(byte a) => (byte)(((a & 0x80) != 0) ? ((a << 1) ^ 0x1B) & 0xFF : (a << 1));

        private static void MixSingleColumn(byte[] a)
        {
            byte t = (byte)(a[0] ^ a[1] ^ a[2] ^ a[3]);
            byte u = a[0];
            a[0] ^= (byte)(t ^ XTime((byte)(a[0] ^ a[1])));
            a[1] ^= (byte)(t ^ XTime((byte)(a[1] ^ a[2])));
            a[2] ^= (byte)(t ^ XTime((byte)(a[2] ^ a[3])));
            a[3] ^= (byte)(t ^ XTime((byte)(a[3] ^ u)));
        }

        private static void MixColumns(List<byte[]> s)
        {
            for (int i = 0; i < 4; i++)
                MixSingleColumn(s[i]);
        }


        // key expansion
        private static List<byte[,]> ExpandKey()
        {
            int nRounds = 10; // 16 bytes keys
            byte[] masterKey = Key;
            List<byte[]> keyCols = BytesToMatrix(masterKey);
            int iterationSize = masterKey.Length / 4;
            int i = 1;
            byte[] rCon = new byte[] { 0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36, 0x6C, 0xD8, 0xAB, 0x4D, 0x9A, 0x2F, 0x5E, 0xBC, 0x63, 0xC6, 0x97, 0x35, 0x6A, 0xD4, 0xB3, 0x7D, 0xFA, 0xEF, 0xC5, 0x91, 0x39 };

            while (keyCols.Count < (nRounds + 1) * 4)
            {
                byte[] word = keyCols[^1].ToArray();

                if (keyCols.Count % iterationSize == 0)
                {
                    // rotate
                    var first = word[0];
                    Array.Copy(word, 1, word, 0, word.Length - 1);
                    word[^1] = first;

                    // sbox
                    for (int k = 0; k < 4; k++) word[k] = SBox[word[k]];

                    word[0] ^= rCon[i];
                    i++;
                }
                else if (masterKey.Length == 32 && keyCols.Count % iterationSize == 4)
                {
                    for (int k = 0; k < 4; k++) word[k] = SBox[word[k]];
                }

                byte[] prev = keyCols[keyCols.Count - iterationSize];
                for (int k = 0; k < 4; k++) word[k] ^= prev[k];

                keyCols.Add(word);
            }

            var res = new List<byte[,]>();

            for (int x = 0; x < keyCols.Count / 4; x++)
            {
                byte[,] m = new byte[4, 4];

                for (int c = 0; c < 4; c++)
                    for (int r = 0; r < 4; r++)
                        m[c, r] = keyCols[x * 4 + c][r];   // swap indices

                res.Add(m);
            }
            return res;
        }

        private static List<byte[]> BytesToMatrix(byte[] text)
        {
            var rows = new List<byte[]>();
            for (int i = 0; i < text.Length; i += 4)
                rows.Add(new byte[] { text[i], text[i + 1], text[i + 2], text[i + 3] });
            return rows;
        }

        private static byte[] MatrixToBytes(List<byte[]> m)
        {
            byte[] r = new byte[16];
            int idx = 0;
            for (int i = 0; i < 4; i++)
                for (int j = 0; j < 4; j++)
                    r[idx++] = m[i][j];
            return r;
        }
    }
}
