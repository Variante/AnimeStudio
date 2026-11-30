using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;

namespace AnimeStudio.Endfield
{
    /// <summary>
    /// Reads the stage bytecode of an Endfield <c>HGShader</c> (ClassID <c>HGSC</c>).
    ///
    /// Proven layout (exact, from the serialized object plus the CAB's
    /// <c>.resS</c> node): every <c>compressedBackendPackages</c> entry with
    /// <c>usesArchiveBackedStageCode</c> owns one code archive in that
    /// <c>.resS</c>; a package's <c>codeChunks[].fileOffset</c> is relative to its
    /// archive. Each chunk is a Zstandard frame (<c>compressionType</c> 6) that
    /// inflates to exactly <c>decompressedSize</c>. Platform 4 chunks are DXBC,
    /// platform 18 chunks SPIR-V. The package's own
    /// <c>compressedArtifactPayload</c> is another Zstandard frame holding the
    /// backend reflection/binding artifact; its first 40 bytes restate the
    /// package header.
    ///
    /// Each archive's offset and size in the <c>.resS</c> is stored per package as a
    /// StreamingInfo appended after the TypeTree fields (see
    /// <see cref="ReadStreamingTail"/>); the TypeTree reader reports those bytes as
    /// unread. The decoder fails closed: the tail must parse to one record per
    /// package, chunks must end exactly at their archive's size, and every chunk
    /// must start with a Zstandard frame and inflate to its declared size, or no
    /// chunk is returned. The archives are observed to tile the resource in package
    /// order on 16-byte boundaries; that is reported, not relied on. <c>contentHash</c> and
    /// <c>serializedContentHash</c> are not a hash of the stored or inflated
    /// bytes (not MD5/SHA/xxHash), so they are carried, not verified.
    /// Not proven: the layout of the artifact body after its header.
    /// </summary>
    public static class HGShaderCodeArchive
    {
        public const int ZstdCompression = 6;
        private const int ArchiveAlignment = 16;
        private const int ArtifactHeaderLength = 40;
        private static readonly byte[] ZstdMagic = { 0x28, 0xB5, 0x2F, 0xFD };

        public sealed class Chunk
        {
            public int PackageIndex;
            public int ChunkIndex;
            public int ProgramType;
            public long ResourceOffset;
            public int CompressedSize;
            public byte[] Code;
            public string Encoding;
            public string ContentHash;
            public string SerializedContentHash;
        }

        public sealed class Package
        {
            public int Index;
            public int ProgramType;
            public int CompilerPlatform;
            public string ArchiveGuid;
            public long ArchiveOffset;
            public long ArchiveLength;
            public byte[] Artifact;
            public bool ArtifactHeaderMatches;
            public List<Chunk> Chunks = new();
        }

        public sealed class Result
        {
            public string Status;
            public string Detail;
            public string ResourceName;
            public long ResourceLength = -1;
            public bool ArchivesTileResource;
            public List<Package> Packages = new();
        }

        public static Result Decode(Object shader, OrderedDictionary typed)
        {
            var result = new Result { ResourceName = shader.assetsFile.fileName + ".resS" };
            try
            {
                var packages = AsList(typed["compressedBackendPackages"]);
                var archived = packages.Cast<object>().Select(p => (OrderedDictionary)p)
                    .Where(p => Convert.ToBoolean(p["usesArchiveBackedStageCode"]))
                    .ToList();
                if (archived.Count == 0)
                {
                    result.Status = "noArchiveBackedCode";
                    return result;
                }
                if (archived.Count != packages.Count)
                {
                    return Fail(result, "mixedArchiveBacking", $"{archived.Count} of {packages.Count} packages use archive-backed stage code");
                }
                var placements = ReadStreamingTail(shader.GetRawData(), packages.Count, out var tailError);
                if (placements == null)
                {
                    return Fail(result, "streamingTailUnreadable", tailError);
                }
                result.ResourceName = placements[0].Path[(placements[0].Path.LastIndexOf('/') + 1)..];
                if (placements.Any(x => x.Path != placements[0].Path))
                {
                    return Fail(result, "mixedResources", "package archives name different resources");
                }

                var resource = ReadResource(shader, result.ResourceName);
                if (resource == null)
                {
                    return Fail(result, "resourceUnavailable", $"{result.ResourceName} is not loaded");
                }
                result.ResourceLength = resource.Length;

                long tiledEnd = 0;
                for (int pi = 0; pi < packages.Count; pi++)
                {
                    var p = (OrderedDictionary)packages[pi];
                    var archiveOffset = placements[pi].Offset;
                    var archiveSize = placements[pi].Size;
                    if (archiveOffset < 0 || archiveOffset + archiveSize > resource.Length)
                    {
                        return Fail(result, "archiveOutOfRange", $"package {pi} archive {archiveOffset}+{archiveSize} exceeds {result.ResourceName} length {resource.Length}");
                    }
                    var package = new Package
                    {
                        Index = pi,
                        ProgramType = Convert.ToInt32(p["programType"]),
                        CompilerPlatform = Convert.ToInt32(p["compilerPlatform"]),
                        ArchiveGuid = Hash128Hex(((OrderedDictionary)p["codeArchive"])["archiveGuid"]),
                        ArchiveOffset = archiveOffset,
                    };
                    package.Artifact = InflateArtifact(p, pi);
                    package.ArtifactHeaderMatches = ArtifactHeaderMatches(package.Artifact, p);

                    var chunks = AsList(p["codeChunks"]);
                    long archiveLength = 0;
                    for (int ci = 0; ci < chunks.Count; ci++)
                    {
                        var c = (OrderedDictionary)chunks[ci];
                        var fileOffset = Convert.ToInt64(c["fileOffset"]);
                        var compressedSize = Convert.ToInt32(c["compressedSize"]);
                        var decompressedSize = Convert.ToInt32(c["decompressedSize"]);
                        var compressionType = Convert.ToInt32(c["compressionType"]);
                        if (compressionType != ZstdCompression)
                        {
                            return Fail(result, "unsupportedCompression", $"package {pi} chunk {ci} compressionType {compressionType}");
                        }
                        var offset = archiveOffset + fileOffset;
                        if (fileOffset < 0 || compressedSize <= 0 || fileOffset + compressedSize > archiveSize)
                        {
                            return Fail(result, "chunkOutOfRange", $"package {pi} chunk {ci} at {fileOffset}+{compressedSize} exceeds its archive size {archiveSize}");
                        }
                        var frame = resource.AsSpan((int)offset, compressedSize);
                        if (!frame.StartsWith(ZstdMagic))
                        {
                            return Fail(result, "chunkNotZstd", $"package {pi} chunk {ci} at {offset} does not start with a Zstandard frame");
                        }
                        var code = Inflate(frame, decompressedSize, $"package {pi} chunk {ci}");
                        package.Chunks.Add(new Chunk
                        {
                            PackageIndex = pi,
                            ChunkIndex = ci,
                            ProgramType = Convert.ToInt32(c["programType"]),
                            ResourceOffset = offset,
                            CompressedSize = compressedSize,
                            Code = code,
                            Encoding = DetectEncoding(code),
                            ContentHash = Hash128Hex(c["contentHash"]),
                            SerializedContentHash = Hash128Hex(c["serializedContentHash"]),
                        });
                        archiveLength = Math.Max(archiveLength, fileOffset + compressedSize);
                    }
                    if (archiveLength != archiveSize)
                    {
                        result.Packages.Clear();
                        return Fail(result, "archiveSizeMismatch", $"package {pi} chunks end at {archiveLength} but its archive is {archiveSize} bytes");
                    }
                    package.ArchiveLength = archiveSize;
                    result.Packages.Add(package);
                    tiledEnd = archiveOffset == tiledEnd ? Align(archiveOffset + archiveSize) : -1;
                }

                // Observed: archives tile the resource in package order on 16-byte
                // boundaries. Reported, not required: the stored offsets are authoritative.
                result.ArchivesTileResource = tiledEnd == resource.Length;
                result.Status = "decoded";
                return result;
            }
            catch (InvalidDataException e)
            {
                result.Packages.Clear();
                return Fail(result, "inflateFailed", e.Message);
            }
        }

        public sealed class Placement
        {
            public long Offset;
            public long Size;
            public string Path;
        }

        /// <summary>
        /// The bytes the serialized TypeTree does not describe: one Unity
        /// StreamingInfo per backend package (<c>u64 offset</c>, <c>u32 size</c>,
        /// 4-byte-aligned length-prefixed path), appended without a count after the
        /// TypeTree fields. Every record names the same <c>archive:/CAB-x/CAB-x.resS</c>
        /// path, so the tail length is fixed by the package count and path length; a
        /// candidate is accepted only if every record's length field equals that
        /// path length and ends exactly at the object's last byte.
        /// </summary>
        public static List<Placement> ReadStreamingTail(byte[] raw, int count, out string error)
        {
            error = null;
            if (count <= 0 || raw == null || raw.Length < 16)
            {
                error = "no package count or object too short";
                return null;
            }
            for (int pathLength = 1; pathLength < 1024; pathLength++)
            {
                var recordSize = 16 + Align4(pathLength);
                var start = raw.Length - (long)count * recordSize;
                if (start < 0) break;
                var placements = new List<Placement>(count);
                var position = (int)start;
                for (int i = 0; i < count && placements != null; i++)
                {
                    var offset = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(position));
                    var size = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(position + 8));
                    var length = BinaryPrimitives.ReadInt32LittleEndian(raw.AsSpan(position + 12));
                    var path = length == pathLength ? System.Text.Encoding.UTF8.GetString(raw, position + 16, length) : null;
                    if (path == null || !path.StartsWith("archive:/", StringComparison.Ordinal))
                    {
                        placements = null;
                        break;
                    }
                    placements.Add(new Placement { Offset = offset, Size = size, Path = path });
                    position += recordSize;
                }
                if (placements != null)
                {
                    return placements;
                }
            }
            error = $"the last {count} records are not StreamingInfo entries naming an archive:/ resource";
            return null;
        }

        private static int Align4(int value) => (value + 3) & ~3;

        public static string DetectEncoding(ReadOnlySpan<byte> code)
        {
            if (code.Length >= 4)
            {
                var magic = BinaryPrimitives.ReadUInt32LittleEndian(code);
                if (magic == 0x43425844) return "DXBC";
                if (magic == 0x07230203) return "SPIRV";
            }
            return "unknown";
        }

        private static Result Fail(Result result, string status, string detail)
        {
            result.Status = status;
            result.Detail = detail;
            return result;
        }

        private static long Align(long value) => (value + ArchiveAlignment - 1) / ArchiveAlignment * ArchiveAlignment;

        private static byte[] ReadResource(Object shader, string name)
        {
            if (!shader.assetsFile.assetsManager.resourceFileReaders.TryGetValue(name, out var reader))
            {
                return null;
            }
            lock (reader)
            {
                var stream = reader.BaseStream;
                var length = stream.Length;
                if (length > int.MaxValue)
                {
                    throw new InvalidDataException($"{name} is {length} bytes");
                }
                var saved = stream.Position;
                stream.Position = 0;
                var data = reader.ReadBytes((int)length);
                stream.Position = saved;
                return data;
            }
        }

        private static byte[] InflateArtifact(OrderedDictionary package, int index)
        {
            var compressionType = Convert.ToInt32(package["artifactCompressionType"]);
            var size = Convert.ToInt32(package["artifactDecompressedSize"]);
            var payload = AsBytes(package["compressedArtifactPayload"]);
            if (compressionType != ZstdCompression || !payload.AsSpan().StartsWith(ZstdMagic))
            {
                throw new InvalidDataException($"package {index} artifact compressionType {compressionType} is not a Zstandard frame");
            }
            return Inflate(payload, size, $"package {index} artifact");
        }

        private static bool ArtifactHeaderMatches(byte[] artifact, OrderedDictionary p)
        {
            if (artifact.Length < ArtifactHeaderLength) return false;
            var s = artifact.AsSpan();
            return s[0] == (byte)Convert.ToSByte(p["programType"])
                && s[1] == (byte)Convert.ToSByte(p["compilerPlatform"])
                && BinaryPrimitives.ReadUInt32LittleEndian(s[4..]) == Convert.ToUInt32(p["compilerBackendVersion"])
                && BinaryPrimitives.ReadUInt32LittleEndian(s[8..]) == Convert.ToUInt32(p["compileContextHash"])
                && BinaryPrimitives.ReadUInt32LittleEndian(s[12..]) == Convert.ToUInt32(p["platformSignature"])
                && BinaryPrimitives.ReadUInt32LittleEndian(s[16..]) == Convert.ToUInt32(p["featureProfileBuildTarget"])
                && BinaryPrimitives.ReadUInt32LittleEndian(s[20..]) == Convert.ToUInt32(p["featureProfileSignature"])
                && BinaryPrimitives.ReadUInt64LittleEndian(s[24..]) == Convert.ToUInt64(p["requiredRuntimeCaps"])
                && BinaryPrimitives.ReadUInt64LittleEndian(s[32..]) == Convert.ToUInt64(p["compileFeatures"]);
        }

        private static byte[] Inflate(ReadOnlySpan<byte> frame, int expected, string what)
        {
            using var decompressor = new ZstdSharp.Decompressor();
            byte[] output;
            try
            {
                output = decompressor.Unwrap(frame).ToArray();
            }
            catch (Exception e) when (e is not InvalidDataException)
            {
                throw new InvalidDataException($"{what}: Zstandard error {e.Message}");
            }
            if (output.Length != expected)
            {
                throw new InvalidDataException($"{what} inflated to {output.Length} bytes, expected {expected}");
            }
            return output;
        }

        private static IList AsList(object value) => value as IList ?? Array.Empty<object>();

        private static byte[] AsBytes(object value) => value switch
        {
            byte[] bytes => bytes,
            IList list => list.Cast<object>().Select(Convert.ToByte).ToArray(),
            _ => Array.Empty<byte>(),
        };

        private static string Hash128Hex(object value)
        {
            if (value is not OrderedDictionary hash) return null;
            var bytes = new byte[16];
            for (int i = 0; i < 16; i++)
            {
                bytes[i] = Convert.ToByte(hash[$"bytes[{i}]"]);
            }
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }
    }
}
