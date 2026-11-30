using AnimeStudio.PInvoke;
using SharpGen.Runtime;
using AnimeStudio.ShaderRecovery;
using Smolv;
using SpirV;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vortice.D3DCompiler;

namespace AnimeStudio
{
    public static class ShaderConverter
    {
        internal const int EndfieldShaderSubProgramVersion = 0x0C11FFE2;
        internal const int EndfieldD3D11ProgramType = 33;
        private const int MaxShaderProgramBodyChars = 32 * 1024 * 1024;

        [ThreadStatic]
        private static ShaderExportContext s_currentExportContext;

        internal static ShaderExportContext CurrentExportContext => s_currentExportContext;

        internal sealed class ShaderExportContext
        {
            private int m_programBodyChars;

            private readonly string m_bytecodeSidecarRoot;
            private int m_sidecarIndex;
            private readonly List<Dictionary<string, object>> m_sidecarEntries = new List<Dictionary<string, object>>();

            internal ShaderExportContext(string bytecodeSidecarRoot, Shader shader)
            {
                m_bytecodeSidecarRoot = bytecodeSidecarRoot;
                IsEndfield = shader?.assetsFile?.game?.Type.IsArknightsEndfieldCB3() == true
                    || shader?.assetsFile?.game?.Type.IsArknightsEndfield() == true;
                ShaderCab = shader?.assetsFile?.fileName ?? string.Empty;
                ShaderSourceOriginalPath = shader?.assetsFile?.originalPath ?? string.Empty;
                ShaderPathId = shader?.m_PathID ?? 0;
                ShaderName = shader?.Name ?? string.Empty;
            }

            internal bool HasBytecodeSidecarRoot => !string.IsNullOrEmpty(m_bytecodeSidecarRoot);
            internal bool IsEndfield { get; }
            internal int? ShaderLOD { get; set; }
            internal string ShaderCab { get; }
            internal string ShaderSourceOriginalPath { get; }
            internal long ShaderPathId { get; }
            internal string ShaderName { get; }

            internal bool CanAppendProgramBody => m_programBodyChars < MaxShaderProgramBodyChars;

            internal void AppendProgramBody(StringBuilder sb, string body, string bodyKind)
            {
                if (string.IsNullOrEmpty(body))
                {
                    return;
                }

                if (body.Length <= MaxShaderProgramBodyChars - m_programBodyChars)
                {
                    sb.Append(body);
                    m_programBodyChars += body.Length;
                    return;
                }

                m_programBodyChars = MaxShaderProgramBodyChars;
                AppendProgramBodySkipped(sb, $"{bodyKind} ({body.Length.ToString(CultureInfo.InvariantCulture)} chars)");
            }

            internal void AppendProgramBodySkipped(StringBuilder sb, string bodyKind)
            {
                sb.Append($"// AnimeStudio: omitted {SanitizeComment(bodyKind)} body because shader program text budget ");
                sb.Append($"{MaxShaderProgramBodyChars.ToString(CultureInfo.InvariantCulture)} chars was reached.\n");
                sb.Append("// AnimeStudio: bytecode was parsed; hash, offset, and size comments above preserve identity.\n");
            }

            internal void WriteBytecodeSidecar(
                StringBuilder sb,
                string kind,
                string extension,
                ReadOnlySpan<byte> data,
                string metadataJson = null,
                string encoding = null,
                int? sourceOffset = null,
                int? sourceSize = null)
            {
                if (string.IsNullOrEmpty(m_bytecodeSidecarRoot) || data.IsEmpty)
                {
                    return;
                }

                try
                {
                    Directory.CreateDirectory(m_bytecodeSidecarRoot);
                    var fileName = $"{m_sidecarIndex.ToString("D4", CultureInfo.InvariantCulture)}_{SanitizeFileNamePart(kind)}{extension}";
                    m_sidecarIndex++;
                    var path = Path.Combine(m_bytecodeSidecarRoot, fileName);
                    var payload = data.ToArray();
                    File.WriteAllBytes(path, payload);
                    var manifestEntry = BuildManifestEntry(fileName, payload, metadataJson, encoding, sourceOffset, sourceSize);
                    m_sidecarEntries.Add(manifestEntry);
                    sb.Append($"// AnimeStudio bytecode sidecar: {fileName}\n");
                    if (!string.IsNullOrEmpty(metadataJson))
                    {
                        var metadataFileName = fileName + ".metadata.json";
                        File.WriteAllText(Path.Combine(m_bytecodeSidecarRoot, metadataFileName), metadataJson, new UTF8Encoding(false));
                        sb.Append($"// AnimeStudio shader metadata sidecar: {metadataFileName}\n");
                    }
                }
                catch (Exception ex)
                {
                    var reason = SanitizeComment(ex.Message);
                    sb.Append($"// AnimeStudio bytecode sidecar write failed: {reason}\n");
                    Logger.Warning($"Shader bytecode sidecar write failed: {reason}");
                }
            }

            internal void WriteManifest()
            {
                if (string.IsNullOrEmpty(m_bytecodeSidecarRoot))
                {
                    return;
                }

                try
                {
                    Directory.CreateDirectory(m_bytecodeSidecarRoot);
                    var manifest = new
                    {
                        schema = "animestudio.shader-subprogram.v1",
                        shader = new
                        {
                            cab = ShaderCab,
                            pathId = ShaderPathId,
                            name = ShaderName,
                            sourceOriginalPath = ShaderSourceOriginalPath,
                        },
                        entries = m_sidecarEntries,
                    };
                    var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
                    File.WriteAllText(Path.Combine(m_bytecodeSidecarRoot, "manifest.json"), json, new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    var reason = SanitizeComment(ex.Message);
                    Logger.Warning($"Shader bytecode manifest write failed: {reason}");
                }
            }

            private Dictionary<string, object> BuildManifestEntry(
                string fileName,
                byte[] payload,
                string metadataJson,
                string encoding,
                int? sourceOffset,
                int? sourceSize)
            {
                using var metadata = TryParseMetadata(metadataJson);
                var root = metadata?.RootElement;
                var decodedStage = encoding == "DXBC"
                    ? ShaderSubProgram.TryGetDxbcProgramStage(payload)
                    : string.Empty;
                var serializedStage = GetString(root, "SourceSerializedProgramStage") ?? string.Empty;
                var entry = new Dictionary<string, object>
                {
                    ["fileName"] = fileName,
                    ["encoding"] = encoding ?? string.Empty,
                    ["stage"] = decodedStage ?? string.Empty,
                    ["serializedStage"] = serializedStage,
                    ["decodedStage"] = decodedStage ?? string.Empty,
                    ["sourceOffset"] = sourceOffset ?? 0,
                    ["sourceSize"] = sourceSize ?? payload.Length,
                    ["rawSourceOffset"] = sourceOffset ?? 0,
                    ["rawSourceSize"] = sourceSize ?? payload.Length,
                    ["byteCount"] = payload.Length,
                    ["sha256"] = ShaderRecoveryContract.ComputeSha256Hex(payload),
                    ["shaderCab"] = ShaderCab,
                    ["shaderPathId"] = ShaderPathId,
                    ["shaderName"] = ShaderName,
                    ["shaderSourceOriginalPath"] = ShaderSourceOriginalPath,
                    ["shaderLOD"] = GetInt(root, "SourceShaderLOD"),
                    ["subShaderIndex"] = GetInt(root, "SourceSubShaderIndex"),
                    ["passIndex"] = GetInt(root, "SourcePassIndex"),
                    ["passName"] = GetString(root, "SourcePassName") ?? string.Empty,
                    ["subProgramIndex"] = GetInt(root, "SourceSubProgramIndex"),
                    ["programBlobIndex"] = GetUInt(root, "SourceProgramBlobIndex"),
                    ["platform"] = GetString(root, "SourceCompilerPlatform") ?? string.Empty,
                    ["programType"] = GetString(root, "SourceProgramType") ?? string.Empty,
                    ["programTypeValue"] = GetInt(root, "SourceProgramTypeValue"),
                    ["shaderHardwareTier"] = GetInt(root, "SourceShaderHardwareTier"),
                    ["keywords"] = GetStringArray(root, "SourceCompiledKeywords"),
                    ["localKeywords"] = GetStringArray(root, "SourceLocalKeywords"),
                };
                return entry;
            }

            private static JsonDocument TryParseMetadata(string metadataJson)
            {
                if (string.IsNullOrEmpty(metadataJson))
                {
                    return null;
                }

                try
                {
                    return JsonDocument.Parse(metadataJson);
                }
                catch (JsonException)
                {
                    return null;
                }
            }

            private static string GetString(JsonElement? root, string name)
            {
                return root.HasValue
                    && root.Value.ValueKind == JsonValueKind.Object
                    && root.Value.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            }

            private static int? GetInt(JsonElement? root, string name)
            {
                return root.HasValue
                    && root.Value.ValueKind == JsonValueKind.Object
                    && root.Value.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.Number
                    && value.TryGetInt32(out var result)
                    ? result
                    : null;
            }

            private static uint? GetUInt(JsonElement? root, string name)
            {
                return root.HasValue
                    && root.Value.ValueKind == JsonValueKind.Object
                    && root.Value.TryGetProperty(name, out var value)
                    && value.ValueKind == JsonValueKind.Number
                    && value.TryGetUInt32(out var result)
                    ? result
                    : null;
            }

            private static string[] GetStringArray(JsonElement? root, string name)
            {
                if (!root.HasValue
                    || root.Value.ValueKind != JsonValueKind.Object
                    || !root.Value.TryGetProperty(name, out var value)
                    || value.ValueKind != JsonValueKind.Array)
                {
                    return Array.Empty<string>();
                }

                return value.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .ToArray();
            }
        }

        private sealed class ShaderDescriptorBindingMetadata
        {
            public string Name { get; set; } = string.Empty;
            public int NameIndex { get; set; }
            public int BindingIndex { get; set; }
            public int DescriptorType { get; set; }
            public uint PackedBinding { get; set; }
            public uint PackedInfo { get; set; }
        }

        private sealed class ShaderDescriptorSetMetadata
        {
            public string Name { get; set; } = string.Empty;
            public int NameIndex { get; set; } = -1;
            public int SetId { get; set; }
            public int MaxBindingIndex { get; set; }
            public List<ShaderDescriptorBindingMetadata> Bindings { get; set; } = new List<ShaderDescriptorBindingMetadata>();
        }

        private sealed class ShaderConstantFieldMetadata
        {
            public string Name { get; set; } = string.Empty;
            public int NameIndex { get; set; } = -1;
            public int Index { get; set; }
            public int ArraySize { get; set; }
            public int Type { get; set; }
            public int RowCount { get; set; }
            public int ColumnCount { get; set; }
            public bool IsMatrix { get; set; }
        }

        private sealed class ShaderConstantBufferMetadata
        {
            public string Name { get; set; } = string.Empty;
            public int NameIndex { get; set; } = -1;
            public List<ShaderConstantFieldMetadata> MatrixParameters { get; set; } = new List<ShaderConstantFieldMetadata>();
            public List<ShaderConstantFieldMetadata> VectorParameters { get; set; } = new List<ShaderConstantFieldMetadata>();
            public List<object> StructParameters { get; set; } = new List<object>();
            public int Size { get; set; }
            public bool IsPartialCB { get; set; }
        }

        internal static bool IsEndfieldD3D11ProgramType(ShaderGpuProgramType programType)
        {
            return (int)programType == EndfieldD3D11ProgramType;
        }
        public static string Convert(this Shader shader, string bytecodeSidecarRoot = null)
        {
            var previousContext = s_currentExportContext;
            var isEndfield = shader.assetsFile.game.Type.IsArknightsEndfieldCB3()
                || shader.assetsFile.game.Type.IsArknightsEndfield();
            s_currentExportContext = new ShaderExportContext(bytecodeSidecarRoot, shader);
            try
            {
                if (shader.platformInfos != null)
                {
                    return null;
                }
                try
                {
                    return ConvertCore(shader);
                }
                catch (Exception ex) when (IsRecoverableShaderBlobFailure(ex))
                {
                    return header + ConvertUnsupportedShader(shader, ex);
                }
            }
            finally
            {
                s_currentExportContext?.WriteManifest();
                s_currentExportContext = previousContext;
            }
        }

        private static string ConvertCore(Shader shader)
        {
            if (shader.m_SubProgramBlob != null) //5.3 - 5.4
            {
                var decompressedBytes = new byte[shader.decompressedSize];
                var numWrite = LZ4.Instance.Decompress(shader.m_SubProgramBlob, decompressedBytes);
                if (numWrite != shader.decompressedSize)
                {
                    throw new IOException($"Lz4 decompression error, write {numWrite} bytes but expected {shader.decompressedSize} bytes");
                }
                using (var blobReader = new EndianBinaryReader(new MemoryStream(decompressedBytes), EndianType.LittleEndian))
                {
                    var program = new ShaderProgram(blobReader, shader);
                    program.Read(blobReader, 0);
                    return header + program.Export(Encoding.UTF8.GetString(shader.m_Script));
                }
            }

            if (shader.subShaderBlobs != null && shader.subShaderBlobs.Count > 0)
            {
                return header + ConvertSerializedShader(shader, shader.subShaderBlobs);
            }

            if (shader.compressedBlob != null) //5.5 and up
            {
                return header + ConvertSerializedShader(shader);
            }

            return header + Encoding.UTF8.GetString(shader.m_Script);
        }

        private static bool IsRecoverableShaderBlobFailure(Exception ex)
        {
            return ex is IOException
                || ex is ArgumentException
                || ex is ArgumentOutOfRangeException
                || ex is IndexOutOfRangeException
                || ex is NotSupportedException;
        }

        private static string ConvertUnsupportedShader(Shader shader, Exception ex)
        {
            var reason = ClassifyShaderBlobFailure(shader, ex);
            Logger.Warning(
                $"Shader {shader.Name} exported without bytecode " +
                $"[PathID={shader.m_PathID}, SourceFile={shader.assetsFile?.fileName ?? ""}, " +
                $"SourceOriginalPath={shader.assetsFile?.originalPath ?? ""}]: {reason}"
            );

            var sb = new StringBuilder();
            sb.Append($"// AnimeStudio shader bytecode unavailable: {SanitizeComment(reason)}\n");
            sb.Append("// Parsed Shader metadata was exported; compiled subprogram bytecode was skipped.\n");

            if (shader.m_ParsedForm != null)
            {
                sb.Append(ConvertSerializedShader(shader.m_ParsedForm, shader.platforms ?? Array.Empty<ShaderCompilerPlatform>(), null, reason));
            }
            else
            {
                sb.Append($"Shader \"{EscapeShaderName(shader.Name)}\" {{\n}}\n");
            }

            return sb.ToString();
        }

        private static string ClassifyShaderBlobFailure(Shader shader, Exception ex)
        {
            var storage = DescribeShaderStorage(shader);
            var message = ex.Message ?? ex.GetType().Name;
            var match = Regex.Match(message, @"ReadAlignedString requests (\d+) bytes at offset (0x[0-9A-Fa-f]+)");
            if (match.Success && uint.TryParse(match.Groups[1].Value, out var length))
            {
                return $"unsupported shader bytecode blob layout (string length decoded as {length}/0x{length:X8}/'{FormatFourCC(length)}' at {match.Groups[2].Value}); {storage}";
            }

            if (message.Contains("Lz4 decompression error", StringComparison.OrdinalIgnoreCase))
            {
                return $"unsupported or encrypted shader compressed blob ({message}); {storage}";
            }

            return $"unsupported shader bytecode blob ({ex.GetType().Name}: {message}); {storage}";
        }

        private static string DescribeShaderStorage(Shader shader)
        {
            var parts = new List<string>();
            if (shader.subShaderBlobs != null)
            {
                parts.Add($"subShaderBlobs={shader.subShaderBlobs.Count}");
            }
            if (shader.compressedBlob != null)
            {
                parts.Add($"compressedBlob={shader.compressedBlob.Length} bytes");
            }
            if (shader.platforms != null)
            {
                parts.Add($"platforms={shader.platforms.Length}");
            }
            parts.Add($"compressionType={shader.m_CompressionType}");
            return string.Join(", ", parts);
        }

        private static string FormatFourCC(uint value)
        {
            var bytes = BitConverter.GetBytes(value);
            var chars = bytes.Select(x => x >= 32 && x <= 126 ? (char)x : '.').ToArray();
            return new string(chars);
        }

        private static string SanitizeComment(string value)
        {
            return (value ?? "unknown").Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string SanitizeFileNamePart(string value)
        {
            var input = string.IsNullOrWhiteSpace(value) ? "shader_bytecode" : value;
            var chars = input.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' ? ch : '_').ToArray();
            var sanitized = new string(chars).Trim('_');
            return string.IsNullOrEmpty(sanitized) ? "shader_bytecode" : sanitized;
        }

        private static string EscapeShaderName(string value)
        {
            return (value ?? "Unnamed Shader").Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static string BuildShaderRecoveryMetadataJson(
            SerializedProgramParameters commonParameters,
            SerializedProgramParameters variantParameters,
            EndfieldShaderParameterRecord endfieldParameterRecord,
            uint? parameterBlobIndex,
            IReadOnlyList<KeyValuePair<string, int>> nameIndices,
            int subShaderIndex,
            int passIndex,
            string passName,
            string stage,
            int subProgramIndex,
            uint blobIndex,
            ShaderGpuProgramType gpuProgramType,
            string compilerPlatform,
            int shaderHardwareTier,
            IReadOnlyList<string> compiledKeywords,
            IReadOnlyList<string> localKeywords)
        {
            if (CurrentExportContext?.HasBytecodeSidecarRoot != true)
            {
                return null;
            }

            IEnumerable<T> MergeParameters<T>(Func<SerializedProgramParameters, List<T>> selector)
            {
                if (commonParameters != null)
                {
                    foreach (var value in selector(commonParameters) ?? new List<T>())
                    {
                        yield return value;
                    }
                }
                if (variantParameters != null && !ReferenceEquals(commonParameters, variantParameters))
                {
                    foreach (var value in selector(variantParameters) ?? new List<T>())
                    {
                        yield return value;
                    }
                }
            }

            var namesByIndex = new Dictionary<int, string>();
            if (nameIndices != null)
            {
                foreach (var pair in nameIndices)
                {
                    if (!string.IsNullOrEmpty(pair.Key) && !namesByIndex.ContainsKey(pair.Value))
                    {
                        namesByIndex.Add(pair.Value, pair.Key);
                    }
                }
            }

            string ResolveName(int nameIndex)
            {
                return namesByIndex.TryGetValue(nameIndex, out var name) ? name : string.Empty;
            }

            var isEndfield = CurrentExportContext?.IsEndfield == true;

            (int Set, int Binding) DecodeBinding(int packedIndex)
            {
                if (!isEndfield || packedIndex == -1)
                {
                    return (0, packedIndex);
                }

                var packed = unchecked((uint)packedIndex);
                if ((packed & 0xFF000000u) == 0)
                {
                    return (0, packedIndex);
                }
                return ((int)((packed >> 16) & 0xFFu), (int)(packed & 0xFFFFu));
            }

            int DecodeBindingIndex(int packedIndex)
            {
                return DecodeBinding(packedIndex).Binding;
            }

            int NormalizeDescriptorType(int descriptorType)
            {
                if (!isEndfield)
                {
                    return descriptorType;
                }

                return descriptorType switch
                {
                    0 => 1, // VK_DESCRIPTOR_TYPE_SAMPLER
                    1 or 2 or 4 => 2, // combined/sampled image or uniform texel buffer
                    3 => 3, // storage image
                    5 or 7 or 9 => 5, // storage texel/buffer variants
                    6 or 8 => 4, // uniform buffer variants
                    _ => 0,
                };
            }

            var vectors = MergeParameters(parameters => parameters.m_VectorParams).ToList();
            var matrices = MergeParameters(parameters => parameters.m_MatrixParams).ToList();
            var textures = MergeParameters(parameters => parameters.m_TextureParams).ToList();
            var buffers = MergeParameters(parameters => parameters.m_BufferParams).ToList();
            var constantBuffers = MergeParameters(parameters => parameters.m_ConstantBuffers).ToList();
            var constantBufferBindings = MergeParameters(parameters => parameters.m_ConstantBufferBindings).ToList();
            var uavs = MergeParameters(parameters => parameters.m_UAVParams).ToList();
            var samplers = MergeParameters(parameters => parameters.m_Samplers).ToList();
            var serializedDescriptorSets = MergeParameters(parameters => parameters.m_DescriptorSetParams).ToList();

            ShaderConstantFieldMetadata ConvertVector(VectorParameter parameter)
            {
                return new ShaderConstantFieldMetadata
                {
                    Name = ResolveName(parameter.m_NameIndex),
                    NameIndex = parameter.m_NameIndex,
                    Index = parameter.m_Index,
                    ArraySize = parameter.m_ArraySize,
                    Type = (int)parameter.m_Type,
                    RowCount = unchecked((byte)parameter.m_Dim),
                    ColumnCount = (byte)1,
                    IsMatrix = false,
                };
            }

            ShaderConstantFieldMetadata ConvertMatrix(MatrixParameter parameter)
            {
                return new ShaderConstantFieldMetadata
                {
                    Name = ResolveName(parameter.m_NameIndex),
                    NameIndex = parameter.m_NameIndex,
                    Index = parameter.m_Index,
                    ArraySize = parameter.m_ArraySize,
                    Type = (int)parameter.m_Type,
                    RowCount = unchecked((byte)parameter.m_RowCount),
                    ColumnCount = (byte)4,
                    IsMatrix = true,
                };
            }

            object ConvertStruct(StructParameter parameter)
            {
                return new
                {
                    Name = ResolveName(parameter.m_NameIndex),
                    NameIndex = parameter.m_NameIndex,
                    Index = parameter.m_Index,
                    ArraySize = parameter.m_ArraySize,
                    StructSize = parameter.m_StructSize,
                    VectorMembers = (parameter.m_VectorParams ?? new List<VectorParameter>()).Select(ConvertVector).ToArray(),
                    MatrixMembers = (parameter.m_MatrixParams ?? new List<MatrixParameter>()).Select(ConvertMatrix).ToArray(),
                };
            }

            object ConvertBuffer(BufferBinding parameter)
            {
                return new
                {
                    Name = ResolveName(parameter.m_NameIndex),
                    NameIndex = parameter.m_NameIndex,
                    Index = DecodeBindingIndex(parameter.m_Index),
                    ArraySize = parameter.m_ArraySize,
                };
            }

            ShaderConstantBufferMetadata ConvertConstantBuffer(ConstantBuffer parameter)
            {
                return new ShaderConstantBufferMetadata
                {
                    Name = ResolveName(parameter.m_NameIndex),
                    NameIndex = parameter.m_NameIndex,
                    MatrixParameters = (parameter.m_MatrixParams ?? new List<MatrixParameter>()).Select(ConvertMatrix).ToList(),
                    VectorParameters = (parameter.m_VectorParams ?? new List<VectorParameter>()).Select(ConvertVector).ToList(),
                    StructParameters = (parameter.m_StructParams ?? new List<StructParameter>()).Select(ConvertStruct).ToList(),
                    Size = parameter.m_Size,
                    IsPartialCB = parameter.m_IsPartialCB,
                };
            }

            var constantBufferPayload = constantBuffers.Select(ConvertConstantBuffer).ToList();
            var constantBuffersByName = constantBufferPayload
                .Where(buffer => !string.IsNullOrEmpty(buffer.Name))
                .GroupBy(buffer => buffer.Name, StringComparer.Ordinal)
                .Where(group => group.Count() == 1)
                .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
            if (endfieldParameterRecord?.ConstantBufferTableParsed == true)
            {
                foreach (var recoveredBuffer in endfieldParameterRecord.ConstantBuffers)
                {
                    if (!constantBuffersByName.TryGetValue(recoveredBuffer.Name, out var target))
                    {
                        target = new ShaderConstantBufferMetadata
                        {
                            Name = recoveredBuffer.Name,
                            Size = recoveredBuffer.Size,
                            IsPartialCB = true,
                        };
                        constantBufferPayload.Add(target);
                        constantBuffersByName.Add(target.Name, target);
                    }
                    else if (target.Size != recoveredBuffer.Size)
                    {
                        // Shared parameters are a partial layout. A variant
                        // can reserve a larger buffer while retaining those
                        // shared fields; rejecting that extent drops every
                        // variant-only field. Do not shrink a shared layout or
                        // reconcile conflicting complete layouts this way.
                        if (!target.IsPartialCB || recoveredBuffer.Size < target.Size)
                        {
                            continue;
                        }
                        target.Size = recoveredBuffer.Size;
                    }

                    var fieldsByName = target.MatrixParameters
                        .Concat(target.VectorParameters)
                        .Where(field => !string.IsNullOrEmpty(field.Name))
                        .GroupBy(field => field.Name, StringComparer.Ordinal)
                        .Where(group => group.Count() == 1)
                        .ToDictionary(group => group.Key, group => group.Single(), StringComparer.Ordinal);
                    foreach (var recoveredField in recoveredBuffer.Fields)
                    {
                        var isMatrix = recoveredField.RowCount > 1 && recoveredField.ColumnCount > 1;
                        var converted = new ShaderConstantFieldMetadata
                        {
                            Name = recoveredField.Name,
                            Index = recoveredField.ByteOffset,
                            ArraySize = recoveredField.ArraySize,
                            Type = recoveredField.Kind,
                            RowCount = recoveredField.RowCount,
                            ColumnCount = recoveredField.ColumnCount,
                            IsMatrix = isMatrix,
                        };
                        if (fieldsByName.TryGetValue(converted.Name, out var existing))
                        {
                            if (existing.Index != converted.Index
                                || existing.ArraySize != converted.ArraySize
                                || existing.Type != converted.Type
                                || existing.RowCount != converted.RowCount
                                || existing.ColumnCount != converted.ColumnCount
                                || existing.IsMatrix != converted.IsMatrix)
                            {
                                continue;
                            }
                            continue;
                        }
                        if (isMatrix)
                        {
                            target.MatrixParameters.Add(converted);
                        }
                        else
                        {
                            target.VectorParameters.Add(converted);
                        }
                        fieldsByName.Add(converted.Name, converted);
                    }
                    target.IsPartialCB = true;
                }
            }

            var descriptorSets = new Dictionary<int, ShaderDescriptorSetMetadata>();
            var descriptorBindings = new Dictionary<(int Set, int Binding, int Type), ShaderDescriptorBindingMetadata>();

            void AddDescriptorBinding(
                int setId,
                int bindingIndex,
                int descriptorType,
                string name,
                int nameIndex,
                uint packedBinding = 0,
                uint packedInfo = 0,
                string setName = null,
                int setNameIndex = -1)
            {
                if (setId < 0 || bindingIndex < 0 || descriptorType <= 0)
                {
                    return;
                }

                if (!descriptorSets.TryGetValue(setId, out var set))
                {
                    set = new ShaderDescriptorSetMetadata
                    {
                        Name = setName ?? string.Empty,
                        NameIndex = setNameIndex,
                        SetId = setId,
                    };
                    descriptorSets.Add(setId, set);
                }
                else if (!string.IsNullOrEmpty(setName) && string.IsNullOrEmpty(set.Name))
                {
                    set.Name = setName;
                    set.NameIndex = setNameIndex;
                }

                if (bindingIndex > set.MaxBindingIndex)
                {
                    set.MaxBindingIndex = bindingIndex;
                }

                var key = (setId, bindingIndex, descriptorType);
                if (!descriptorBindings.TryGetValue(key, out var binding))
                {
                    binding = new ShaderDescriptorBindingMetadata
                    {
                        Name = name ?? string.Empty,
                        NameIndex = nameIndex,
                        BindingIndex = bindingIndex,
                        DescriptorType = descriptorType,
                        PackedBinding = packedBinding,
                        PackedInfo = packedInfo,
                    };
                    descriptorBindings.Add(key, binding);
                    set.Bindings.Add(binding);
                }
                else if (!string.IsNullOrEmpty(name) && string.IsNullOrEmpty(binding.Name))
                {
                    binding.Name = name;
                    binding.NameIndex = nameIndex;
                }

                if (packedBinding != 0 && binding.PackedBinding == 0)
                {
                    binding.PackedBinding = packedBinding;
                }
                if (packedInfo != 0 && binding.PackedInfo == 0)
                {
                    binding.PackedInfo = packedInfo;
                }
            }

            foreach (var descriptorSet in serializedDescriptorSets)
            {
                var setName = ResolveName(descriptorSet.m_NameIndex);
                foreach (var binding in descriptorSet.m_SetBindings ?? new List<SetBinding>())
                {
                    AddDescriptorBinding(
                        descriptorSet.m_SetId,
                        binding.m_BindingIndex,
                        NormalizeDescriptorType(binding.m_DescriptorType),
                        ResolveName(binding.m_NameIndex),
                        binding.m_NameIndex,
                        binding.m_PackedBinding,
                        binding.m_PackedInfo,
                        setName,
                        descriptorSet.m_NameIndex);
                }
            }

            if (endfieldParameterRecord != null)
            {
                foreach (var descriptorSet in endfieldParameterRecord.DescriptorSets)
                {
                    foreach (var binding in descriptorSet.Bindings)
                    {
                        AddDescriptorBinding(
                            descriptorSet.SetId,
                            binding.BindingIndex,
                            NormalizeDescriptorType(binding.DescriptorType),
                            binding.Name,
                            -1,
                            binding.PackedBinding,
                            binding.PackedInfo,
                            descriptorSet.Name,
                            -1);
                    }
                }
            }

            foreach (var texture in textures)
            {
                var decoded = DecodeBinding(texture.m_Index);
                AddDescriptorBinding(decoded.Set, decoded.Binding, 2, ResolveName(texture.m_NameIndex), texture.m_NameIndex, unchecked((uint)texture.m_Index));
            }
            foreach (var buffer in buffers)
            {
                var decoded = DecodeBinding(buffer.m_Index);
                AddDescriptorBinding(decoded.Set, decoded.Binding, 2, ResolveName(buffer.m_NameIndex), buffer.m_NameIndex, unchecked((uint)buffer.m_Index));
            }
            foreach (var binding in constantBufferBindings)
            {
                var decoded = DecodeBinding(binding.m_Index);
                AddDescriptorBinding(decoded.Set, decoded.Binding, 4, ResolveName(binding.m_NameIndex), binding.m_NameIndex, unchecked((uint)binding.m_Index));
            }
            foreach (var uav in uavs)
            {
                var decoded = DecodeBinding(uav.m_Index);
                AddDescriptorBinding(decoded.Set, decoded.Binding, 5, ResolveName(uav.m_NameIndex), uav.m_NameIndex, unchecked((uint)uav.m_Index));
            }
            foreach (var sampler in samplers)
            {
                var decoded = DecodeBinding(sampler.bindPoint);
                AddDescriptorBinding(decoded.Set, decoded.Binding, 1, string.Empty, -1, unchecked((uint)sampler.bindPoint));
            }

            var samplerPayload = new List<object>();
            var emittedSamplerBindings = new HashSet<(int SetId, int BindingIndex)>();
            if (endfieldParameterRecord != null)
            {
                foreach (var descriptorSet in endfieldParameterRecord.DescriptorSets)
                {
                    foreach (var binding in descriptorSet.Bindings.Where(binding => binding.DescriptorType == 0))
                    {
                        if (!emittedSamplerBindings.Add((descriptorSet.SetId, binding.BindingIndex)))
                        {
                            continue;
                        }
                        var staticStateKnown = binding.PackedInfo != 0x0001FFFFu;
                        samplerPayload.Add(new
                        {
                            Sampler = binding.PackedInfo,
                            BindPoint = binding.BindingIndex,
                            Name = binding.Name,
                            PackedBinding = binding.PackedBinding,
                            PackedInfo = binding.PackedInfo,
                            StaticSamplerState = staticStateKnown ? "encoded" : "unknown",
                            StaticSamplerStateKnown = staticStateKnown,
                        });
                    }
                }
            }
            foreach (var sampler in samplers)
            {
                var decoded = DecodeBinding(sampler.bindPoint);
                if (!emittedSamplerBindings.Add((decoded.Set, decoded.Binding)))
                {
                    continue;
                }
                samplerPayload.Add(new
                {
                    Sampler = sampler.sampler,
                    BindPoint = decoded.Binding,
                    Name = (string)null,
                    PackedBinding = unchecked((uint)sampler.bindPoint),
                    PackedInfo = sampler.sampler,
                    StaticSamplerState = (string)null,
                    StaticSamplerStateKnown = false,
                });
            }

            var payload = new
            {
                VectorParameters = vectors.Select(ConvertVector).ToArray(),
                MatrixParameters = matrices.Select(ConvertMatrix).ToArray(),
                TextureParameters = textures.Select(parameter => new
                {
                    Name = ResolveName(parameter.m_NameIndex),
                    NameIndex = parameter.m_NameIndex,
                    Index = DecodeBindingIndex(parameter.m_Index),
                    SamplerIndex = DecodeBindingIndex(parameter.m_SamplerIndex),
                    MultiSampled = parameter.m_MultiSampled,
                    Dim = unchecked((byte)parameter.m_Dim),
                }).ToArray(),
                BufferParameters = buffers.Select(ConvertBuffer).ToArray(),
                ConstantBufferParameters = constantBufferPayload.ToArray(),
                BufferBindingParameters = constantBufferBindings.Select(ConvertBuffer).ToArray(),
                UAVParameters = uavs.Select(parameter => new
                {
                    Name = ResolveName(parameter.m_NameIndex),
                    NameIndex = parameter.m_NameIndex,
                    Index = DecodeBindingIndex(parameter.m_Index),
                    OriginalIndex = DecodeBindingIndex(parameter.m_OriginalIndex),
                }).ToArray(),
                SamplerParameters = samplerPayload.ToArray(),
                DescriptorSetParameters = descriptorSets.Values.OrderBy(set => set.SetId).ToArray(),
                EntryPoint = "main",
                DebugName =
                    $"subshader{subShaderIndex.ToString(CultureInfo.InvariantCulture)}/" +
                    $"pass{passIndex.ToString(CultureInfo.InvariantCulture)}:" +
                    $"{passName ?? string.Empty}/{stage}/" +
                    $"blob{blobIndex.ToString(CultureInfo.InvariantCulture)}/{gpuProgramType}",
                SourceShaderLOD = CurrentExportContext?.ShaderLOD,
                SourceSubShaderIndex = subShaderIndex,
                SourcePassIndex = passIndex,
                SourcePassName = passName ?? string.Empty,
                SourceSerializedProgramStage = stage,
                SourceSubProgramIndex = subProgramIndex,
                SourceCompilerPlatform = compilerPlatform ?? string.Empty,
                SourceShaderHardwareTier = shaderHardwareTier,
                SourceProgramBlobIndex = blobIndex,
                SourceProgramType = IsEndfieldD3D11ProgramType(gpuProgramType)
                    ? "EndfieldD3D11"
                    : gpuProgramType.ToString(),
                SourceProgramTypeValue = (int)gpuProgramType,
                SourceParameterBlobIndex = parameterBlobIndex,
                SourceEndfieldParameterRecordParsed = endfieldParameterRecord != null,
                SourceEndfieldConstantBufferTableParsed =
                    endfieldParameterRecord?.ConstantBufferTableParsed == true,
                SourceCombinedProgramContainer = endfieldParameterRecord != null,
                SourceCompiledKeywords = (compiledKeywords ?? Array.Empty<string>()).ToArray(),
                SourceLocalKeywords = (localKeywords ?? Array.Empty<string>()).ToArray(),
                UsedMaterials = Array.Empty<string>(),
            };

            return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        }

        private static bool IsZstdFrame(ReadOnlySpan<byte> data) =>
            data.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(data) == 0xFD2FB528u;

        private static string ConvertSerializedShader(Shader shader, IReadOnlyList<SubShaderBlob> subShaderBlobs)
        {
            if (subShaderBlobs.Count == 1)
            {
                return ConvertSerializedShader(shader, subShaderBlobs[0]);
            }

            var sb = new StringBuilder();
            foreach (var subShaderBlob in subShaderBlobs)
            {
                sb.Append($"// Endfield Shader LOD {subShaderBlob.m_ShaderLOD}\n");
                sb.Append(ConvertSerializedShader(shader, subShaderBlob));
                sb.Append("\n");
            }
            return sb.ToString();
        }

        private static string ConvertSerializedShader(Shader shader, SubShaderBlob subShaderBlob)
        {
            var previousShaderLod = CurrentExportContext?.ShaderLOD;
            if (CurrentExportContext != null)
            {
                CurrentExportContext.ShaderLOD = subShaderBlob.m_ShaderLOD;
            }
            try
            {
                return ConvertSerializedShader(
                    shader,
                    subShaderBlob.m_CompressedBlob,
                    subShaderBlob.m_Offsets,
                    subShaderBlob.m_CompressedLengths,
                    subShaderBlob.m_DecompressedLengths,
                    subShaderBlob.m_ShaderLOD,
                    subShaderBlob.m_HgPlatforms);
            }
            finally
            {
                if (CurrentExportContext != null)
                {
                    CurrentExportContext.ShaderLOD = previousShaderLod;
                }
            }
        }

        private static string ConvertSerializedShader(Shader shader)
        {
            return ConvertSerializedShader(
                shader,
                shader.compressedBlob,
                shader.offsets,
                shader.compressedLengths,
                shader.decompressedLengths,
                null);
        }

        private static string ConvertSerializedShader(
            Shader shader,
            byte[] compressedBlob,
            uint[][] offsets,
            uint[][] compressedLengths,
            uint[][] decompressedLengths,
            int? shaderLod,
            IReadOnlyList<HgShaderBlobPlatform> hgPlatforms = null)
        {
            var length = shader.platforms.Length;
            if (hgPlatforms != null && hgPlatforms.Count != length)
            {
                throw new InvalidDataException($"HGSCLRU shader blob has {hgPlatforms.Count} platform range tables for {length} platforms.");
            }
            var shaderPrograms = new ShaderProgram[length];
            for (var i = 0; i < length; i++)
            {
                // A shader without passes serializes empty per-platform rows;
                // that platform then simply has no program blob.
                if (i >= offsets.Length || i >= compressedLengths.Length || i >= decompressedLengths.Length)
                {
                    continue;
                }
                for (var j = 0; j < offsets[i].Length; j++)
                {
                    var offset = offsets[i][j];
                    var compressedLength = compressedLengths[i][j];
                    var decompressedLength = decompressedLengths[i][j];
                    if (compressedLength == 0 && decompressedLength == 0)
                    {
                        // Shaders without programs (e.g. Standard) serialize a
                        // single all-zero row per platform.
                        continue;
                    }
                    var decompressedBytes = new byte[decompressedLength];
                    if (shader.assetsFile.game.Type.IsGISubGroup())
                    {
                        Buffer.BlockCopy(compressedBlob, (int)offset, decompressedBytes, 0, (int)decompressedLength);
                    }
                    else
                    {
                        var compressedSlice = compressedBlob.AsSpan().Slice((int)offset, (int)compressedLength);
                        if (IsZstdFrame(compressedSlice))
                        {
                            // Endfield's external HGSCLRU blobs (.resS) store each
                            // platform program as one Zstandard frame.
                            using var decompressor = new ZstdSharp.Decompressor();
                            var numWrite = decompressor.Unwrap(compressedSlice, decompressedBytes.AsSpan());
                            if (numWrite != decompressedLength)
                            {
                                throw new IOException($"Zstd decompression error, write {numWrite} bytes but expected {decompressedLength} bytes");
                            }
                        }
                        else
                        {
                            var numWrite = LZ4.Instance.Decompress(compressedSlice, decompressedBytes.AsSpan().Slice(0, (int)decompressedLength));
                            if (numWrite != decompressedLength)
                            {
                                throw new IOException($"Lz4 decompression error, write {numWrite} bytes but expected {decompressedLength} bytes");
                            }
                        }
                    }
                    using (var blobReader = new EndianBinaryReader(new MemoryStream(decompressedBytes), EndianType.LittleEndian))
                    {
                        if (j == 0)
                        {
                            // HGSCLRU blobs carry the subprogram entry table in the
                            // serialized Shader; the decompressed bytes hold only
                            // the subprograms themselves.
                            shaderPrograms[i] = hgPlatforms != null
                                ? new ShaderProgram(hgPlatforms[i], shader)
                                : new ShaderProgram(blobReader, shader);
                        }
                        if (shaderPrograms[i] == null)
                        {
                            throw new InvalidDataException($"Shader program segment {j} for platform {i} precedes its entry table.");
                        }
                        shaderPrograms[i].Read(blobReader, j);
                    }
                }
            }

            var sb = new StringBuilder();
            for (var platformIndex = 0; platformIndex < shaderPrograms.Length; platformIndex++)
            {
                var shaderProgram = shaderPrograms[platformIndex];
                var entryCount = shaderProgram?.entries?.Length ?? 0;
                var availableCount = shaderProgram?.m_SubPrograms?.Count(subProgram => subProgram != null) ?? 0;
                var platform = platformIndex < shader.platforms.Length
                    ? shader.platforms[platformIndex].ToString()
                    : "unknown";
                sb.Append("// AnimeStudio shader program blob: ");
                if (shaderLod.HasValue)
                {
                    sb.Append($"shader LOD {shaderLod.Value.ToString(CultureInfo.InvariantCulture)}, ");
                }
                sb.Append($"platform {platform}, entries {entryCount.ToString(CultureInfo.InvariantCulture)}, ");
                sb.Append($"available {availableCount.ToString(CultureInfo.InvariantCulture)}.\n");
            }
            if (shaderPrograms.All(program => program?.entries?.Length is null or 0))
            {
                sb.Append("// AnimeStudio: this shader LOD blob contains no serialized program entries.\n");
                return sb.ToString();
            }
            sb.Append(ConvertSerializedShader(shader.m_ParsedForm, shader.platforms, shaderPrograms));
            return sb.ToString();
        }

        private static string ConvertSerializedShader(SerializedShader m_ParsedForm, ShaderCompilerPlatform[] platforms, ShaderProgram[] shaderPrograms, string unavailableReason = null)
        {
            var sb = new StringBuilder();
            sb.Append($"Shader \"{m_ParsedForm.m_Name}\" {{\n");

            sb.Append(ConvertSerializedProperties(m_ParsedForm.m_PropInfo));

            for (int subShaderIndex = 0; subShaderIndex < m_ParsedForm.m_SubShaders.Count; subShaderIndex++)
            {
                sb.Append(ConvertSerializedSubShader(
                    m_ParsedForm.m_SubShaders[subShaderIndex],
                    platforms,
                    shaderPrograms,
                    subShaderIndex,
                    unavailableReason));
            }

            if (!string.IsNullOrEmpty(m_ParsedForm.m_FallbackName))
            {
                sb.Append($"Fallback \"{m_ParsedForm.m_FallbackName}\"\n");
            }

            if (!string.IsNullOrEmpty(m_ParsedForm.m_CustomEditorName))
            {
                sb.Append($"CustomEditor \"{m_ParsedForm.m_CustomEditorName}\"\n");
            }

            sb.Append("}");
            return sb.ToString();
        }

        private static string ConvertSerializedSubShader(
            SerializedSubShader m_SubShader,
            ShaderCompilerPlatform[] platforms,
            ShaderProgram[] shaderPrograms,
            int subShaderIndex,
            string unavailableReason = null)
        {
            var sb = new StringBuilder();
            sb.Append("SubShader {\n");
            if (m_SubShader.m_LOD != 0)
            {
                sb.Append($" LOD {m_SubShader.m_LOD}\n");
            }

            sb.Append(ConvertSerializedTagMap(m_SubShader.m_Tags, 1));

            for (int passIndex = 0; passIndex < m_SubShader.m_Passes.Count; passIndex++)
            {
                sb.Append(ConvertSerializedPass(
                    m_SubShader.m_Passes[passIndex],
                    platforms,
                    shaderPrograms,
                    subShaderIndex,
                    passIndex,
                    unavailableReason));
            }
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string ConvertSerializedPass(
            SerializedPass m_Passe,
            ShaderCompilerPlatform[] platforms,
            ShaderProgram[] shaderPrograms,
            int subShaderIndex,
            int passIndex,
            string unavailableReason = null)
        {
            var sb = new StringBuilder();
            var passName = string.IsNullOrEmpty(m_Passe.m_Name)
                ? m_Passe.m_State?.m_Name ?? string.Empty
                : m_Passe.m_Name;
            switch (m_Passe.m_Type)
            {
                case PassType.Normal:
                    sb.Append(" Pass ");
                    break;
                case PassType.Use:
                    sb.Append(" UsePass ");
                    break;
                case PassType.Grab:
                    sb.Append(" GrabPass ");
                    break;
            }
            if (m_Passe.m_Type == PassType.Use)
            {
                sb.Append($"\"{m_Passe.m_UseName}\"\n");
            }
            else
            {
                sb.Append("{\n");

                if (m_Passe.m_Type == PassType.Grab)
                {
                    if (!string.IsNullOrEmpty(m_Passe.m_TextureName))
                    {
                        sb.Append($"  \"{m_Passe.m_TextureName}\"\n");
                    }
                }
                else
                {
                    sb.Append(ConvertSerializedShaderState(m_Passe.m_State));

                    if (HasSerializedProgramSubPrograms(m_Passe.progVertex))
                    {
                        sb.Append("Program \"vp\" {\n");
                        sb.Append(ConvertSerializedProgram(m_Passe.progVertex, platforms, shaderPrograms, m_Passe.m_NameIndices, subShaderIndex, passIndex, passName, "vertex", unavailableReason));
                        sb.Append("}\n");
                    }

                    if (HasSerializedProgramSubPrograms(m_Passe.progFragment))
                    {
                        sb.Append("Program \"fp\" {\n");
                        sb.Append(ConvertSerializedProgram(m_Passe.progFragment, platforms, shaderPrograms, m_Passe.m_NameIndices, subShaderIndex, passIndex, passName, "fragment", unavailableReason));
                        sb.Append("}\n");
                    }

                    if (HasSerializedProgramSubPrograms(m_Passe.progGeometry))
                    {
                        sb.Append("Program \"gp\" {\n");
                        sb.Append(ConvertSerializedProgram(m_Passe.progGeometry, platforms, shaderPrograms, m_Passe.m_NameIndices, subShaderIndex, passIndex, passName, "geometry", unavailableReason));
                        sb.Append("}\n");
                    }

                    if (HasSerializedProgramSubPrograms(m_Passe.progHull))
                    {
                        sb.Append("Program \"hp\" {\n");
                        sb.Append(ConvertSerializedProgram(m_Passe.progHull, platforms, shaderPrograms, m_Passe.m_NameIndices, subShaderIndex, passIndex, passName, "hull", unavailableReason));
                        sb.Append("}\n");
                    }

                    if (HasSerializedProgramSubPrograms(m_Passe.progDomain))
                    {
                        sb.Append("Program \"dp\" {\n");
                        sb.Append(ConvertSerializedProgram(m_Passe.progDomain, platforms, shaderPrograms, m_Passe.m_NameIndices, subShaderIndex, passIndex, passName, "domain", unavailableReason));
                        sb.Append("}\n");
                    }

                    if (HasSerializedProgramSubPrograms(m_Passe.progRayTracing))
                    {
                        sb.Append("Program \"rtp\" {\n");
                        sb.Append(ConvertSerializedProgram(m_Passe.progRayTracing, platforms, shaderPrograms, m_Passe.m_NameIndices, subShaderIndex, passIndex, passName, "raytracing", unavailableReason));
                        sb.Append("}\n");
                    }
                }
                sb.Append("}\n");
            }
            return sb.ToString();
        }

        private static bool HasSerializedProgramSubPrograms(SerializedProgram program)
        {
            return program?.m_SubPrograms?.Count > 0
                || program?.m_PlayerSubPrograms?.Any(group => group.Count > 0) == true;
        }

        private static string ConvertSerializedProgram(SerializedProgram program, ShaderCompilerPlatform[] platforms, ShaderProgram[] shaderPrograms, IReadOnlyList<KeyValuePair<string, int>> nameIndices, int subShaderIndex, int passIndex, string passName, string stage, string unavailableReason = null)
        {
            var sb = new StringBuilder();
            if (program.m_SubPrograms?.Count > 0)
            {
                sb.Append(ConvertSerializedSubPrograms(program.m_SubPrograms, platforms, shaderPrograms, program.m_CommonParameters, nameIndices, subShaderIndex, passIndex, passName, stage, unavailableReason));
            }
            if (program.m_PlayerSubPrograms?.Any(group => group.Count > 0) == true)
            {
                sb.Append(ConvertSerializedPlayerSubPrograms(program.m_PlayerSubPrograms, program.m_ParameterBlobIndices, platforms, shaderPrograms, program.m_CommonParameters, nameIndices, subShaderIndex, passIndex, passName, stage, unavailableReason));
            }
            return sb.ToString();
        }
        private static string ConvertSerializedSubPrograms(List<SerializedSubProgram> m_SubPrograms, ShaderCompilerPlatform[] platforms, ShaderProgram[] shaderPrograms, SerializedProgramParameters commonParameters, IReadOnlyList<KeyValuePair<string, int>> nameIndices, int subShaderIndex, int passIndex, string passName, string stage, string unavailableReason = null)
        {
            var sb = new StringBuilder();
            var groups = m_SubPrograms
                .Select((subProgram, index) => new { SubProgram = subProgram, Index = index })
                .GroupBy(x => x.SubProgram.m_BlobIndex);
            foreach (var group in groups)
            {
                var programs = group.GroupBy(x => x.SubProgram.m_GpuProgramType);
                foreach (var program in programs)
                {
                    if (platforms == null || platforms.Length == 0)
                    {
                        foreach (var subProgramEntry in program)
                        {
                            sb.Append("SubProgram \"unknown\" {\n");
                            AppendUnavailableSubProgram(sb, subProgramEntry.SubProgram, unavailableReason);
                            sb.Append("\n}\n");
                        }
                        continue;
                    }

                    for (int i = 0; i < platforms.Length; i++)
                    {
                        var platform = platforms[i];
                        if (CheckGpuProgramUsable(platform, program.Key))
                        {
                            var subPrograms = program.ToList();
                            var isTier = subPrograms.Count > 1;
                            foreach (var subProgramEntry in subPrograms)
                            {
                                var subProgram = subProgramEntry.SubProgram;
                                sb.Append($"SubProgram \"{GetPlatformString(platform)} ");
                                if (isTier)
                                {
                                    sb.Append($"hw_tier{subProgram.m_ShaderHardwareTier:00} ");
                                }
                                sb.Append("\" {\n");
                                if (TryGetShaderSubProgram(shaderPrograms, i, subProgram.m_BlobIndex, out var parsedSubProgram))
                                {
                                    var metadataJson = BuildShaderRecoveryMetadataJson(
                                        commonParameters,
                                        subProgram.m_Parameters,
                                        null,
                                        null,
                                        nameIndices,
                                        subShaderIndex,
                                        passIndex,
                                        passName,
                                        stage,
                                        subProgramEntry.Index,
                                        subProgram.m_BlobIndex,
                                        subProgram.m_GpuProgramType,
                                        GetPlatformString(platform),
                                        subProgram.m_ShaderHardwareTier,
                                        parsedSubProgram.m_Keywords,
                                        parsedSubProgram.m_LocalKeywords);
                                    sb.Append(parsedSubProgram.Export(metadataJson));
                                }
                                else
                                {
                                    AppendUnavailableSubProgram(sb, subProgram, unavailableReason);
                                }
                                sb.Append("\n}\n");
                            }
                            break;
                        }
                    }
                }
            }
            return sb.ToString();
        }

        private static string ConvertSerializedPlayerSubPrograms(
            List<List<SerializedPlayerSubProgram>> m_PlayerSubPrograms,
            uint[][] m_ParameterBlobIndices,
            ShaderCompilerPlatform[] platforms,
            ShaderProgram[] shaderPrograms,
            SerializedProgramParameters commonParameters,
            IReadOnlyList<KeyValuePair<string, int>> nameIndices,
            int subShaderIndex,
            int passIndex,
            string passName,
            string stage,
            string unavailableReason = null)
        {
            var sb = new StringBuilder();
            var mappedSubPrograms = new List<(SerializedPlayerSubProgram SubProgram, uint? ParameterBlobIndex, int SubProgramIndex)>();
            var subProgramIndex = 0;
            for (var groupIndex = 0; groupIndex < m_PlayerSubPrograms.Count; groupIndex++)
            {
                var playerGroup = m_PlayerSubPrograms[groupIndex];
                var parameterGroup = m_ParameterBlobIndices != null
                    && groupIndex < m_ParameterBlobIndices.Length
                        ? m_ParameterBlobIndices[groupIndex]
                        : null;
                for (var programIndex = 0; programIndex < playerGroup.Count; programIndex++)
                {
                    uint? parameterBlobIndex = parameterGroup != null
                        && programIndex < parameterGroup.Length
                            ? parameterGroup[programIndex]
                            : null;
                    mappedSubPrograms.Add((playerGroup[programIndex], parameterBlobIndex, subProgramIndex++));
                }
            }

            var groups = mappedSubPrograms.GroupBy(x => x.SubProgram.m_BlobIndex);
            foreach (var group in groups)
            {
                var programs = group.GroupBy(x => x.SubProgram.m_GpuProgramType);
                foreach (var program in programs)
                {
                    if (platforms == null || platforms.Length == 0)
                    {
                        foreach (var mappedSubProgram in program)
                        {
                            sb.Append("SubProgram \"unknown\" {\n");
                            AppendUnavailableSubProgram(sb, mappedSubProgram.SubProgram, unavailableReason);
                            sb.Append("\n}\n");
                        }
                        continue;
                    }

                    for (int i = 0; i < platforms.Length; i++)
                    {
                        var platform = platforms[i];
                        if (CheckGpuProgramUsable(platform, program.Key))
                        {
                            foreach (var mappedSubProgram in program)
                            {
                                var subProgram = mappedSubProgram.SubProgram;
                                sb.Append($"SubProgram \"{GetPlatformString(platform)} \" {{\n");
                                if (TryGetShaderSubProgram(shaderPrograms, i, subProgram.m_BlobIndex, out var parsedSubProgram))
                                {
                                    EndfieldShaderParameterRecord endfieldParameterRecord = null;
                                    if (mappedSubProgram.ParameterBlobIndex.HasValue)
                                    {
                                        TryGetEndfieldParameterRecord(
                                            shaderPrograms,
                                            i,
                                            mappedSubProgram.ParameterBlobIndex.Value,
                                            out endfieldParameterRecord);
                                    }
                                    var metadataJson = BuildShaderRecoveryMetadataJson(
                                        commonParameters,
                                        null,
                                        endfieldParameterRecord,
                                        mappedSubProgram.ParameterBlobIndex,
                                        nameIndices,
                                        subShaderIndex,
                                        passIndex,
                                        passName,
                                        stage,
                                        mappedSubProgram.SubProgramIndex,
                                        subProgram.m_BlobIndex,
                                        subProgram.m_GpuProgramType,
                                        GetPlatformString(platform),
                                        -1,
                                        parsedSubProgram.m_Keywords,
                                        parsedSubProgram.m_LocalKeywords);
                                    sb.Append(parsedSubProgram.Export(metadataJson));
                                }
                                else
                                {
                                    AppendUnavailableSubProgram(sb, subProgram, unavailableReason);
                                }
                                sb.Append("\n}\n");
                            }
                            break;
                        }
                    }
                }
            }
            return sb.ToString();
        }

        private static bool TryGetEndfieldParameterRecord(
            ShaderProgram[] shaderPrograms,
            int platformIndex,
            uint parameterBlobIndex,
            out EndfieldShaderParameterRecord parameterRecord)
        {
            parameterRecord = null;
            return TryGetShaderSubProgram(
                    shaderPrograms,
                    platformIndex,
                    parameterBlobIndex,
                    out var parameterSubProgram)
                && (parameterRecord = parameterSubProgram.m_EndfieldParameterRecord) != null;
        }

        private static bool TryGetShaderSubProgram(ShaderProgram[] shaderPrograms, int platformIndex, uint blobIndex, out ShaderSubProgram subProgram)
        {
            subProgram = null;
            if (shaderPrograms == null
                || platformIndex < 0
                || platformIndex >= shaderPrograms.Length
                || shaderPrograms[platformIndex] == null
                || shaderPrograms[platformIndex].m_SubPrograms == null
                || blobIndex > int.MaxValue)
            {
                return false;
            }

            var index = (int)blobIndex;
            if (index < 0 || index >= shaderPrograms[platformIndex].m_SubPrograms.Length)
            {
                return false;
            }

            subProgram = shaderPrograms[platformIndex].m_SubPrograms[index];
            return subProgram != null;
        }

        private static void AppendUnavailableSubProgram(StringBuilder sb, SerializedSubProgram subProgram, string reason)
        {
            sb.Append($"// AnimeStudio: shader bytecode unavailable for blob {subProgram.m_BlobIndex}, gpu {subProgram.m_GpuProgramType}, tier {subProgram.m_ShaderHardwareTier}.");
            if (!string.IsNullOrEmpty(reason))
            {
                sb.Append($" {SanitizeComment(reason)}");
            }
            sb.Append("\n");
        }
        private static void AppendUnavailableSubProgram(StringBuilder sb, SerializedPlayerSubProgram subProgram, string reason)
        {
            sb.Append($"// AnimeStudio: shader bytecode unavailable for blob {subProgram.m_BlobIndex}, gpu {subProgram.m_GpuProgramType}.");
            if (!string.IsNullOrEmpty(reason))
            {
                sb.Append($" {SanitizeComment(reason)}");
            }
            sb.Append("\n");
        }
        private static string ConvertSerializedShaderState(SerializedShaderState m_State)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(m_State.m_Name))
            {
                sb.Append($"  Name \"{m_State.m_Name}\"\n");
            }
            if (m_State.m_LOD != 0)
            {
                sb.Append($"  LOD {m_State.m_LOD}\n");
            }

            sb.Append(ConvertSerializedTagMap(m_State.m_Tags, 2));

            sb.Append(ConvertSerializedShaderRTBlendState(m_State.rtBlend, m_State.rtSeparateBlend));

            if (m_State.alphaToMask.val > 0f)
            {
                sb.Append("  AlphaToMask On\n");
            }

            if (m_State.zClip?.val != 1f) //ZClip On
            {
                sb.Append("  ZClip Off\n");
            }

            if (m_State.zTest.val != 4f) //ZTest LEqual
            {
                sb.Append("  ZTest ");
                switch (m_State.zTest.val) //enum CompareFunction
                {
                    case 0f: //kFuncDisabled
                        sb.Append("Off");
                        break;
                    case 1f: //kFuncNever
                        sb.Append("Never");
                        break;
                    case 2f: //kFuncLess
                        sb.Append("Less");
                        break;
                    case 3f: //kFuncEqual
                        sb.Append("Equal");
                        break;
                    case 5f: //kFuncGreater
                        sb.Append("Greater");
                        break;
                    case 6f: //kFuncNotEqual
                        sb.Append("NotEqual");
                        break;
                    case 7f: //kFuncGEqual
                        sb.Append("GEqual");
                        break;
                    case 8f: //kFuncAlways
                        sb.Append("Always");
                        break;
                }

                sb.Append("\n");
            }

            if (m_State.zWrite.val != 1f) //ZWrite On
            {
                sb.Append("  ZWrite Off\n");
            }

            if (m_State.culling.val != 2f) //Cull Back
            {
                sb.Append("  Cull ");
                switch (m_State.culling.val) //enum CullMode
                {
                    case 0f: //kCullOff
                        sb.Append("Off");
                        break;
                    case 1f: //kCullFront
                        sb.Append("Front");
                        break;
                }
                sb.Append("\n");
            }

            if (m_State.offsetFactor.val != 0f || m_State.offsetUnits.val != 0f)
            {
                sb.Append($"  Offset {m_State.offsetFactor.val}, {m_State.offsetUnits.val}\n");
            }

            if (m_State.stencilRef.val != 0f ||
                m_State.stencilReadMask.val != 255f ||
                m_State.stencilWriteMask.val != 255f ||
                m_State.stencilOp.pass.val != 0f ||
                m_State.stencilOp.fail.val != 0f ||
                m_State.stencilOp.zFail.val != 0f ||
                m_State.stencilOp.comp.val != 8f ||
                m_State.stencilOpFront.pass.val != 0f ||
                m_State.stencilOpFront.fail.val != 0f ||
                m_State.stencilOpFront.zFail.val != 0f ||
                m_State.stencilOpFront.comp.val != 8f ||
                m_State.stencilOpBack.pass.val != 0f ||
                m_State.stencilOpBack.fail.val != 0f ||
                m_State.stencilOpBack.zFail.val != 0f ||
                m_State.stencilOpBack.comp.val != 8f)
            {
                sb.Append("  Stencil {\n");
                if (m_State.stencilRef.val != 0f)
                {
                    sb.Append($"   Ref {m_State.stencilRef.val}\n");
                }
                if (m_State.stencilReadMask.val != 255f)
                {
                    sb.Append($"   ReadMask {m_State.stencilReadMask.val}\n");
                }
                if (m_State.stencilWriteMask.val != 255f)
                {
                    sb.Append($"   WriteMask {m_State.stencilWriteMask.val}\n");
                }
                if (m_State.stencilOp.pass.val != 0f ||
                    m_State.stencilOp.fail.val != 0f ||
                    m_State.stencilOp.zFail.val != 0f ||
                    m_State.stencilOp.comp.val != 8f)
                {
                    sb.Append(ConvertSerializedStencilOp(m_State.stencilOp, ""));
                }
                if (m_State.stencilOpFront.pass.val != 0f ||
                    m_State.stencilOpFront.fail.val != 0f ||
                    m_State.stencilOpFront.zFail.val != 0f ||
                    m_State.stencilOpFront.comp.val != 8f)
                {
                    sb.Append(ConvertSerializedStencilOp(m_State.stencilOpFront, "Front"));
                }
                if (m_State.stencilOpBack.pass.val != 0f ||
                    m_State.stencilOpBack.fail.val != 0f ||
                    m_State.stencilOpBack.zFail.val != 0f ||
                    m_State.stencilOpBack.comp.val != 8f)
                {
                    sb.Append(ConvertSerializedStencilOp(m_State.stencilOpBack, "Back"));
                }
                sb.Append("  }\n");
            }

            if (m_State.fogMode != FogMode.Unknown ||
                m_State.fogColor.x.val != 0f ||
                m_State.fogColor.y.val != 0f ||
                m_State.fogColor.z.val != 0f ||
                m_State.fogColor.w.val != 0f ||
                m_State.fogDensity.val != 0f ||
                m_State.fogStart.val != 0f ||
                m_State.fogEnd.val != 0f)
            {
                sb.Append("  Fog {\n");
                if (m_State.fogMode != FogMode.Unknown)
                {
                    sb.Append("   Mode ");
                    switch (m_State.fogMode)
                    {
                        case FogMode.Disabled:
                            sb.Append("Off");
                            break;
                        case FogMode.Linear:
                            sb.Append("Linear");
                            break;
                        case FogMode.Exp:
                            sb.Append("Exp");
                            break;
                        case FogMode.Exp2:
                            sb.Append("Exp2");
                            break;
                    }
                    sb.Append("\n");
                }
                if (m_State.fogColor.x.val != 0f ||
                    m_State.fogColor.y.val != 0f ||
                    m_State.fogColor.z.val != 0f ||
                    m_State.fogColor.w.val != 0f)
                {
                    sb.AppendFormat("   Color ({0},{1},{2},{3})\n",
                        m_State.fogColor.x.val.ToString(CultureInfo.InvariantCulture),
                        m_State.fogColor.y.val.ToString(CultureInfo.InvariantCulture),
                        m_State.fogColor.z.val.ToString(CultureInfo.InvariantCulture),
                        m_State.fogColor.w.val.ToString(CultureInfo.InvariantCulture));
                }
                if (m_State.fogDensity.val != 0f)
                {
                    sb.Append($"   Density {m_State.fogDensity.val.ToString(CultureInfo.InvariantCulture)}\n");
                }
                if (m_State.fogStart.val != 0f ||
                    m_State.fogEnd.val != 0f)
                {
                    sb.Append($"   Range {m_State.fogStart.val.ToString(CultureInfo.InvariantCulture)}, {m_State.fogEnd.val.ToString(CultureInfo.InvariantCulture)}\n");
                }
                sb.Append("  }\n");
            }

            if (m_State.lighting)
            {
                sb.Append($"  Lighting {(m_State.lighting ? "On" : "Off")}\n");
            }

            sb.Append($"  GpuProgramID {m_State.gpuProgramID}\n");

            return sb.ToString();
        }

        private static string ConvertSerializedStencilOp(SerializedStencilOp stencilOp, string suffix)
        {
            var sb = new StringBuilder();
            sb.Append($"   Comp{suffix} {ConvertStencilComp(stencilOp.comp)}\n");
            sb.Append($"   Pass{suffix} {ConvertStencilOp(stencilOp.pass)}\n");
            sb.Append($"   Fail{suffix} {ConvertStencilOp(stencilOp.fail)}\n");
            sb.Append($"   ZFail{suffix} {ConvertStencilOp(stencilOp.zFail)}\n");
            return sb.ToString();
        }

        private static string ConvertStencilOp(SerializedShaderFloatValue op)
        {
            switch (op.val)
            {
                case 0f:
                default:
                    return "Keep";
                case 1f:
                    return "Zero";
                case 2f:
                    return "Replace";
                case 3f:
                    return "IncrSat";
                case 4f:
                    return "DecrSat";
                case 5f:
                    return "Invert";
                case 6f:
                    return "IncrWrap";
                case 7f:
                    return "DecrWrap";
            }
        }

        private static string ConvertStencilComp(SerializedShaderFloatValue comp)
        {
            switch (comp.val)
            {
                case 0f:
                    return "Disabled";
                case 1f:
                    return "Never";
                case 2f:
                    return "Less";
                case 3f:
                    return "Equal";
                case 4f:
                    return "LEqual";
                case 5f:
                    return "Greater";
                case 6f:
                    return "NotEqual";
                case 7f:
                    return "GEqual";
                case 8f:
                default:
                    return "Always";
            }
        }

        private static string ConvertSerializedShaderRTBlendState(List<SerializedShaderRTBlendState> rtBlend, bool rtSeparateBlend)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < rtBlend.Count; i++)
            {
                var blend = rtBlend[i];
                if (blend.srcBlend.val != 1f ||
                    blend.destBlend.val != 0f ||
                    blend.srcBlendAlpha.val != 1f ||
                    blend.destBlendAlpha.val != 0f)
                {
                    sb.Append("  Blend ");
                    if (i != 0 || rtSeparateBlend)
                    {
                        sb.Append($"{i} ");
                    }
                    sb.Append($"{ConvertBlendFactor(blend.srcBlend)} {ConvertBlendFactor(blend.destBlend)}");
                    if (blend.srcBlendAlpha.val != 1f ||
                        blend.destBlendAlpha.val != 0f)
                    {
                        sb.Append($", {ConvertBlendFactor(blend.srcBlendAlpha)} {ConvertBlendFactor(blend.destBlendAlpha)}");
                    }
                    sb.Append("\n");
                }

                if (blend.blendOp.val != 0f ||
                    blend.blendOpAlpha.val != 0f)
                {
                    sb.Append("  BlendOp ");
                    if (i != 0 || rtSeparateBlend)
                    {
                        sb.Append($"{i} ");
                    }
                    sb.Append(ConvertBlendOp(blend.blendOp));
                    if (blend.blendOpAlpha.val != 0f)
                    {
                        sb.Append($", {ConvertBlendOp(blend.blendOpAlpha)}");
                    }
                    sb.Append("\n");
                }

                var val = (int)blend.colMask.val;
                if (val != 0xf)
                {
                    sb.Append("  ColorMask ");
                    if (val == 0)
                    {
                        sb.Append(0);
                    }
                    else
                    {
                        if ((val & 0x2) != 0)
                        {
                            sb.Append("R");
                        }
                        if ((val & 0x4) != 0)
                        {
                            sb.Append("G");
                        }
                        if ((val & 0x8) != 0)
                        {
                            sb.Append("B");
                        }
                        if ((val & 0x1) != 0)
                        {
                            sb.Append("A");
                        }
                    }
                    sb.Append($" {i}\n");
                }
            }
            return sb.ToString();
        }

        private static string ConvertBlendOp(SerializedShaderFloatValue op)
        {
            switch (op.val)
            {
                case 0f:
                default:
                    return "Add";
                case 1f:
                    return "Sub";
                case 2f:
                    return "RevSub";
                case 3f:
                    return "Min";
                case 4f:
                    return "Max";
                case 5f:
                    return "LogicalClear";
                case 6f:
                    return "LogicalSet";
                case 7f:
                    return "LogicalCopy";
                case 8f:
                    return "LogicalCopyInverted";
                case 9f:
                    return "LogicalNoop";
                case 10f:
                    return "LogicalInvert";
                case 11f:
                    return "LogicalAnd";
                case 12f:
                    return "LogicalNand";
                case 13f:
                    return "LogicalOr";
                case 14f:
                    return "LogicalNor";
                case 15f:
                    return "LogicalXor";
                case 16f:
                    return "LogicalEquiv";
                case 17f:
                    return "LogicalAndReverse";
                case 18f:
                    return "LogicalAndInverted";
                case 19f:
                    return "LogicalOrReverse";
                case 20f:
                    return "LogicalOrInverted";
            }
        }

        private static string ConvertBlendFactor(SerializedShaderFloatValue factor)
        {
            switch (factor.val)
            {
                case 0f:
                    return "Zero";
                case 1f:
                default:
                    return "One";
                case 2f:
                    return "DstColor";
                case 3f:
                    return "SrcColor";
                case 4f:
                    return "OneMinusDstColor";
                case 5f:
                    return "SrcAlpha";
                case 6f:
                    return "OneMinusSrcColor";
                case 7f:
                    return "DstAlpha";
                case 8f:
                    return "OneMinusDstAlpha";
                case 9f:
                    return "SrcAlphaSaturate";
                case 10f:
                    return "OneMinusSrcAlpha";
            }
        }

        private static string ConvertSerializedTagMap(SerializedTagMap m_Tags, int intent)
        {
            var sb = new StringBuilder();
            if (m_Tags.tags.Count > 0)
            {
                sb.Append(new string(' ', intent));
                sb.Append("Tags { ");
                foreach (var pair in m_Tags.tags)
                {
                    sb.Append($"\"{pair.Key}\" = \"{pair.Value}\" ");
                }
                sb.Append("}\n");
            }
            return sb.ToString();
        }

        private static string ConvertSerializedProperties(SerializedProperties m_PropInfo)
        {
            var sb = new StringBuilder();
            sb.Append("Properties {\n");
            foreach (var m_Prop in m_PropInfo.m_Props)
            {
                sb.Append(ConvertSerializedProperty(m_Prop));
            }
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string ConvertSerializedProperty(SerializedProperty m_Prop)
        {
            var sb = new StringBuilder();
            foreach (var m_Attribute in m_Prop.m_Attributes)
            {
                sb.Append($"[{m_Attribute}] ");
            }
            foreach (var flag in Enum.GetValues<SerializedPropertyFlag>().Where(x => m_Prop.m_Flags.HasFlag(x)))
            {
                sb.Append($"[{flag}] ");
            }
            sb.Append($"{m_Prop.m_Name} (\"{m_Prop.m_Description}\", ");
            switch (m_Prop.m_Type)
            {
                case SerializedPropertyType.Color:
                    sb.Append("Color");
                    break;
                case SerializedPropertyType.Vector:
                    sb.Append("Vector");
                    break;
                case SerializedPropertyType.Float:
                    sb.Append("Float");
                    break;
                case SerializedPropertyType.Range:
                    sb.Append($"Range({m_Prop.m_DefValue[1]}, {m_Prop.m_DefValue[2]})");
                    break;
                case SerializedPropertyType.Texture:
                    switch (m_Prop.m_DefTexture.m_TexDim)
                    {
                        case TextureDimension.Any:
                            sb.Append("any");
                            break;
                        case TextureDimension.Tex2D:
                            sb.Append("2D");
                            break;
                        case TextureDimension.Tex3D:
                            sb.Append("3D");
                            break;
                        case TextureDimension.Cube:
                            sb.Append("Cube");
                            break;
                        case TextureDimension.Tex2DArray:
                            sb.Append("2DArray");
                            break;
                        case TextureDimension.CubeArray:
                            sb.Append("CubeArray");
                            break;
                    }
                    break;
            }
            sb.Append(") = ");
            switch (m_Prop.m_Type)
            {
                case SerializedPropertyType.Color:
                case SerializedPropertyType.Vector:
                    sb.Append($"({m_Prop.m_DefValue[0]},{m_Prop.m_DefValue[1]},{m_Prop.m_DefValue[2]},{m_Prop.m_DefValue[3]})");
                    break;
                case SerializedPropertyType.Float:
                case SerializedPropertyType.Range:
                    sb.Append(m_Prop.m_DefValue[0]);
                    break;
                case SerializedPropertyType.Texture:
                    sb.Append($"\"{m_Prop.m_DefTexture.m_DefaultName}\" {{ }}");
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
            sb.Append("\n");
            return sb.ToString();
        }

        private static bool CheckGpuProgramUsable(ShaderCompilerPlatform platform, ShaderGpuProgramType programType)
        {
            switch (platform)
            {
                case ShaderCompilerPlatform.GL:
                    return programType == ShaderGpuProgramType.GLLegacy;
                case ShaderCompilerPlatform.D3D9:
                    return programType == ShaderGpuProgramType.DX9VertexSM20
                        || programType == ShaderGpuProgramType.DX9VertexSM30
                        || programType == ShaderGpuProgramType.DX9PixelSM20
                        || programType == ShaderGpuProgramType.DX9PixelSM30;
                case ShaderCompilerPlatform.Xbox360:
                case ShaderCompilerPlatform.PS3:
                case ShaderCompilerPlatform.PSP2:
                case ShaderCompilerPlatform.PS4:
                case ShaderCompilerPlatform.XboxOne:
                case ShaderCompilerPlatform.N3DS:
                case ShaderCompilerPlatform.WiiU:
                case ShaderCompilerPlatform.Switch:
                case ShaderCompilerPlatform.XboxOneD3D12:
                case ShaderCompilerPlatform.GameCoreXboxOne:
                case ShaderCompilerPlatform.GameCoreScarlett:
                case ShaderCompilerPlatform.PS5:
                    return programType == ShaderGpuProgramType.ConsoleVS
                        || programType == ShaderGpuProgramType.ConsoleFS
                        || programType == ShaderGpuProgramType.ConsoleHS
                        || programType == ShaderGpuProgramType.ConsoleDS
                        || programType == ShaderGpuProgramType.ConsoleGS;
                case ShaderCompilerPlatform.PS5NGGC:
                    return programType == ShaderGpuProgramType.PS5NGGC;
                case ShaderCompilerPlatform.D3D11:
                    return programType == ShaderGpuProgramType.DX11VertexSM40
                        || programType == ShaderGpuProgramType.DX11VertexSM50
                        || programType == ShaderGpuProgramType.DX11PixelSM40
                        || programType == ShaderGpuProgramType.DX11PixelSM50
                        || programType == ShaderGpuProgramType.DX11GeometrySM40
                        || programType == ShaderGpuProgramType.DX11GeometrySM50
                        || programType == ShaderGpuProgramType.DX11HullSM50
                        || programType == ShaderGpuProgramType.DX11DomainSM50
                        || IsEndfieldD3D11ProgramType(programType);
                case ShaderCompilerPlatform.GLES20:
                    return programType == ShaderGpuProgramType.GLES;
                case ShaderCompilerPlatform.NaCl: //Obsolete
                    throw new NotSupportedException();
                case ShaderCompilerPlatform.Flash: //Obsolete
                    throw new NotSupportedException();
                case ShaderCompilerPlatform.D3D11_9x:
                    return programType == ShaderGpuProgramType.DX10Level9Vertex
                        || programType == ShaderGpuProgramType.DX10Level9Pixel;
                case ShaderCompilerPlatform.GLES3Plus:
                    return programType == ShaderGpuProgramType.GLES31AEP
                        || programType == ShaderGpuProgramType.GLES31
                        || programType == ShaderGpuProgramType.GLES3;
                case ShaderCompilerPlatform.PSM: //Unknown
                    throw new NotSupportedException();
                case ShaderCompilerPlatform.Metal:
                    return programType == ShaderGpuProgramType.MetalVS
                        || programType == ShaderGpuProgramType.MetalFS;
                case ShaderCompilerPlatform.OpenGLCore:
                    return programType == ShaderGpuProgramType.GLCore32
                        || programType == ShaderGpuProgramType.GLCore41
                        || programType == ShaderGpuProgramType.GLCore43;
                case ShaderCompilerPlatform.Vulkan:
                    return programType == ShaderGpuProgramType.SPIRV;
                default:
                    throw new NotSupportedException();
            }
        }

        public static string GetPlatformString(ShaderCompilerPlatform platform)
        {
            switch (platform)
            {
                case ShaderCompilerPlatform.GL:
                    return "openGL";
                case ShaderCompilerPlatform.D3D9:
                    return "d3d9";
                case ShaderCompilerPlatform.Xbox360:
                    return "xbox360";
                case ShaderCompilerPlatform.PS3:
                    return "ps3";
                case ShaderCompilerPlatform.D3D11:
                    return "d3d11";
                case ShaderCompilerPlatform.GLES20:
                    return "gles";
                case ShaderCompilerPlatform.NaCl:
                    return "glesdesktop";
                case ShaderCompilerPlatform.Flash:
                    return "flash";
                case ShaderCompilerPlatform.D3D11_9x:
                    return "d3d11_9x";
                case ShaderCompilerPlatform.GLES3Plus:
                    return "gles3";
                case ShaderCompilerPlatform.PSP2:
                    return "psp2";
                case ShaderCompilerPlatform.PS4:
                    return "ps4";
                case ShaderCompilerPlatform.XboxOne:
                    return "xboxone";
                case ShaderCompilerPlatform.PSM:
                    return "psm";
                case ShaderCompilerPlatform.Metal:
                    return "metal";
                case ShaderCompilerPlatform.OpenGLCore:
                    return "glcore";
                case ShaderCompilerPlatform.N3DS:
                    return "n3ds";
                case ShaderCompilerPlatform.WiiU:
                    return "wiiu";
                case ShaderCompilerPlatform.Vulkan:
                    return "vulkan";
                case ShaderCompilerPlatform.Switch:
                    return "switch";
                case ShaderCompilerPlatform.XboxOneD3D12:
                    return "xboxone_d3d12";
                case ShaderCompilerPlatform.GameCoreXboxOne:
                    return "xboxone";
                case ShaderCompilerPlatform.GameCoreScarlett:
                    return "xbox_scarlett";
                case ShaderCompilerPlatform.PS5:
                    return "ps5";
                case ShaderCompilerPlatform.PS5NGGC:
                    return "ps5_nggc";
                default:
                    return "unknown";
            }
        }

        private static string header = "//////////////////////////////////////////\n" +
                                      "//\n" +
                                      "// NOTE: This is *not* a valid shader file\n" +
                                      "//\n" +
                                      "///////////////////////////////////////////\n";
    }

    public class ShaderSubProgramEntry
    {
        public int Offset;
        public int Length;
        public int Segment;

        public ShaderSubProgramEntry(EndianBinaryReader reader, int[] version)
        {
            Offset = reader.ReadInt32();
            Length = reader.ReadInt32();
            if (version[0] > 2019 || (version[0] == 2019 && version[1] >= 3)) //2019.3 and up
            {
                Segment = reader.ReadInt32();
            }
        }

        public ShaderSubProgramEntry(HgShaderBlobRange range)
        {
            Offset = checked((int)range.m_Offset);
            Length = checked((int)range.m_Length);
            Segment = checked((int)range.m_Flags);
        }
    }

    public class ShaderProgram
    {
        public ShaderSubProgramEntry[] entries;
        public ShaderSubProgram[] m_SubPrograms;

        private bool hasUpdatedGpuProgram = false;

        public ShaderProgram(EndianBinaryReader reader, Shader shader)
        {
            var subProgramsCapacity = reader.ReadInt32();
            entries = new ShaderSubProgramEntry[subProgramsCapacity];
            for (int i = 0; i < subProgramsCapacity; i++)
            {
                entries[i] = new ShaderSubProgramEntry(reader, shader.version);
            }
            m_SubPrograms = new ShaderSubProgram[subProgramsCapacity];
            if (shader.assetsFile.game.Type.IsGI())
            {
                hasUpdatedGpuProgram = SerializedSubProgram.HasInstancedStructuredBuffers(shader.serializedType) || SerializedSubProgram.HasGlobalLocalKeywordIndices(shader.serializedType);
            }
        }

        public ShaderProgram(HgShaderBlobPlatform platform, Shader shader)
        {
            entries = platform.m_Ranges.Select(range => new ShaderSubProgramEntry(range)).ToArray();
            m_SubPrograms = new ShaderSubProgram[entries.Length];
        }

        public void Read(EndianBinaryReader reader, int segment)
        {
            for (int i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.Segment == segment)
                {
                    reader.BaseStream.Position = entry.Offset;
                    m_SubPrograms[i] = new ShaderSubProgram(reader, hasUpdatedGpuProgram, entry.Length);
                }
            }
        }

        public string Export(string shader)
        {
            var evaluator = new MatchEvaluator(match =>
            {
                var index = int.Parse(match.Groups[1].Value);
                return m_SubPrograms[index].Export();
            });
            shader = Regex.Replace(shader, "GpuProgramIndex (.+)", evaluator);
            return shader;
        }
    }

    public sealed class EndfieldShaderParameterBinding
    {
        public string Name;
        public int BindingIndex;
        public int DescriptorType;
        public uint PackedBinding;
        public uint PackedInfo;
    }

    public sealed class EndfieldShaderParameterSet
    {
        public string Name;
        public int SetId;
        public int MaxBindingIndex;
        public List<EndfieldShaderParameterBinding> Bindings;
    }

    public sealed class EndfieldShaderConstantBufferField
    {
        public string Name;
        public int Kind;
        public int RowCount;
        public int ColumnCount;
        public int ArraySize;
        public int Unknown;
        public int ByteOffset;
    }

    public sealed class EndfieldShaderConstantBuffer
    {
        public string Name;
        public int Size;
        public List<EndfieldShaderConstantBufferField> Fields;
    }

    public sealed class EndfieldShaderParameterRecord
    {
        private const int HeaderSize = 24;
        private const int MaxConstantBufferCount = 256;
        private const int MaxConstantBufferSize = 16 * 1024 * 1024;
        private const int MaxConstantBufferFieldCount = 4096;
        private const int MaxResourceCount = 4096;
        private const int MaxDescriptorSetCount = 32;
        private const int MaxBindingCount = 4096;
        private const int MaxNameLength = 1024;
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        public int DescriptorTailOffset;
        public int ResourceTableOffset;
        public bool ConstantBufferTableParsed;
        public List<EndfieldShaderConstantBuffer> ConstantBuffers;
        public List<EndfieldShaderParameterSet> DescriptorSets;

        public static bool TryParse(byte[] record, out EndfieldShaderParameterRecord parsed)
        {
            parsed = null;
            if (record == null || record.Length < HeaderSize + sizeof(int))
            {
                return false;
            }

            if (BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(0, sizeof(int)))
                != ShaderConverter.EndfieldShaderSubProgramVersion)
            {
                return false;
            }

            EndfieldShaderParameterRecord candidate = null;
            for (var candidateOffset = HeaderSize;
                 candidateOffset <= record.Length - sizeof(int);
                 candidateOffset += sizeof(int))
            {
                var descriptorSetCount = BinaryPrimitives.ReadInt32LittleEndian(
                    record.AsSpan(candidateOffset, sizeof(int)));
                if (descriptorSetCount <= 0 || descriptorSetCount > MaxDescriptorSetCount)
                {
                    continue;
                }

                if (!TryParseDescriptorSets(
                        record,
                        candidateOffset + sizeof(int),
                        descriptorSetCount,
                        out var descriptorSets,
                        out var endOffset)
                    || endOffset != record.Length
                    || descriptorSets.Sum(set => set.Bindings.Count) == 0)
                {
                    continue;
                }

                var parsedCandidate = new EndfieldShaderParameterRecord
                {
                    DescriptorTailOffset = candidateOffset,
                    ResourceTableOffset = -1,
                    ConstantBuffers = new List<EndfieldShaderConstantBuffer>(),
                    DescriptorSets = descriptorSets,
                };
                if (candidate != null)
                {
                    return false;
                }
                candidate = parsedCandidate;
            }

            parsed = candidate;
            if (parsed != null
                && TryParseConstantBufferAndResourceTables(
                    record,
                    parsed.DescriptorTailOffset,
                    out var constantBuffers,
                    out var resourceTableOffset))
            {
                parsed.ConstantBuffers = constantBuffers;
                parsed.ResourceTableOffset = resourceTableOffset;
                parsed.ConstantBufferTableParsed = true;
            }
            return parsed != null;
        }

        private static bool TryParseConstantBufferAndResourceTables(
            byte[] record,
            int descriptorTailOffset,
            out List<EndfieldShaderConstantBuffer> constantBuffers,
            out int resourceTableOffset)
        {
            constantBuffers = new List<EndfieldShaderConstantBuffer>();
            resourceTableOffset = -1;
            List<EndfieldShaderConstantBuffer> uniqueBuffers = null;
            var uniqueBoundary = -1;
            for (var candidateBoundary = HeaderSize + sizeof(int);
                 candidateBoundary <= descriptorTailOffset - sizeof(int);
                 candidateBoundary += sizeof(int))
            {
                if (!TryParseConstantBuffersExact(
                        record,
                        candidateBoundary,
                        out var candidateBuffers)
                    || !TryParseResourceTableExact(
                        record,
                        candidateBoundary,
                        descriptorTailOffset))
                {
                    continue;
                }

                if (uniqueBuffers != null)
                {
                    return false;
                }
                uniqueBuffers = candidateBuffers;
                uniqueBoundary = candidateBoundary;
            }

            if (uniqueBuffers == null)
            {
                return false;
            }
            constantBuffers = uniqueBuffers;
            resourceTableOffset = uniqueBoundary;
            return true;
        }

        private static bool TryParseConstantBuffersExact(
            byte[] record,
            int endOffset,
            out List<EndfieldShaderConstantBuffer> constantBuffers)
        {
            constantBuffers = new List<EndfieldShaderConstantBuffer>();
            var offset = HeaderSize;
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            while (offset < endOffset)
            {
                if (constantBuffers.Count >= MaxConstantBufferCount
                    || !TryReadAlignedString(record, ref offset, out var name)
                    || !seenNames.Add(name)
                    || !TryReadInt32(record, ref offset, out var size)
                    || !TryReadInt32(record, ref offset, out var fieldCount)
                    || size <= 0
                    || size > MaxConstantBufferSize
                    || fieldCount < 0
                    || fieldCount > MaxConstantBufferFieldCount)
                {
                    return false;
                }

                var fields = new List<EndfieldShaderConstantBufferField>(fieldCount);
                var seenFieldNames = new HashSet<string>(StringComparer.Ordinal);
                for (var fieldIndex = 0; fieldIndex < fieldCount; fieldIndex++)
                {
                    if (!TryReadAlignedString(record, ref offset, out var fieldName)
                        || !seenFieldNames.Add(fieldName)
                        || !TryReadInt32(record, ref offset, out var kind)
                        || !TryReadInt32(record, ref offset, out var rowCount)
                        || !TryReadInt32(record, ref offset, out var columnCount)
                        || !TryReadInt32(record, ref offset, out var arraySize)
                        || !TryReadInt32(record, ref offset, out var unknown)
                        || !TryReadInt32(record, ref offset, out var byteOffset)
                        || kind < 0
                        || kind > 16
                        || rowCount <= 0
                        || rowCount > 16
                        || columnCount <= 0
                        || columnCount > 16
                        || arraySize < 0
                        || arraySize > ushort.MaxValue
                        || byteOffset < 0
                        || byteOffset >= size)
                    {
                        return false;
                    }
                    fields.Add(new EndfieldShaderConstantBufferField
                    {
                        Name = fieldName,
                        Kind = kind,
                        RowCount = rowCount,
                        ColumnCount = columnCount,
                        ArraySize = arraySize,
                        Unknown = unknown,
                        ByteOffset = byteOffset,
                    });
                }

                if (!TryReadInt32(record, ref offset, out var structCount)
                    || structCount != 0
                    || offset > endOffset)
                {
                    return false;
                }
                constantBuffers.Add(new EndfieldShaderConstantBuffer
                {
                    Name = name,
                    Size = size,
                    Fields = fields,
                });
            }

            return offset == endOffset && constantBuffers.Count > 0;
        }

        private static bool TryParseResourceTableExact(
            byte[] record,
            int startOffset,
            int endOffset)
        {
            var offset = startOffset;
            if (!TryReadInt32(record, ref offset, out var resourceCount)
                || resourceCount < 0
                || resourceCount > MaxResourceCount)
            {
                return false;
            }
            for (var resourceIndex = 0; resourceIndex < resourceCount; resourceIndex++)
            {
                if (!TryReadAlignedString(record, ref offset, out var resourceName, allowEmpty: true)
                    || !TryReadUInt32(record, ref offset, out var resourceKind)
                    || (resourceName.Length == 0 && resourceKind != 4))
                {
                    return false;
                }
                // Exact Endfield D3D11/Vulkan parameter records use four words
                // for textures and three for CBs, buffers and sampler state.
                // Only sampler state (kind 4) permits an unnamed row. Unknown
                // kinds stay unsupported instead of guessing their width.
                var remainingWordCount = resourceKind switch
                {
                    0 => 3,
                    1 or 2 or 4 => 2,
                    _ => -1,
                };
                if (remainingWordCount < 0) return false;
                for (var wordIndex = 0; wordIndex < remainingWordCount; wordIndex++)
                {
                    if (!TryReadUInt32(record, ref offset, out _))
                    {
                        return false;
                    }
                }
            }
            return offset == endOffset;
        }

        private static bool TryParseDescriptorSets(
            byte[] record,
            int startOffset,
            int descriptorSetCount,
            out List<EndfieldShaderParameterSet> descriptorSets,
            out int endOffset)
        {
            descriptorSets = new List<EndfieldShaderParameterSet>();
            endOffset = startOffset;
            var seenSetIds = new HashSet<int>();
            for (var setIndex = 0; setIndex < descriptorSetCount; setIndex++)
            {
                if (!TryReadAlignedString(record, ref endOffset, out var setName)
                    || !TryReadInt32(record, ref endOffset, out var setId)
                    || !TryReadInt32(record, ref endOffset, out var bindingCount)
                    || !TryReadInt32(record, ref endOffset, out var maxBindingIndex)
                    || setId < 0
                    || setId > byte.MaxValue
                    // Stored set IDs are keys: valid records can omit a set
                    // (for example Global=0, PerObject=2). The row ordinal
                    // cannot establish descriptor-set identity.
                    || !seenSetIds.Add(setId)
                    || bindingCount < 0
                    || bindingCount > MaxBindingCount
                    || maxBindingIndex < -1
                    || maxBindingIndex > ushort.MaxValue)
                {
                    return false;
                }

                var bindings = new List<EndfieldShaderParameterBinding>(bindingCount);
                var seenBindingIndices = new HashSet<int>();
                for (var bindingIndex = 0; bindingIndex < bindingCount; bindingIndex++)
                {
                    if (!TryReadAlignedString(record, ref endOffset, out var bindingName)
                        || !TryReadInt32(record, ref endOffset, out var nativeBindingIndex)
                        || !TryReadInt32(record, ref endOffset, out var descriptorType)
                        || !TryReadUInt32(record, ref endOffset, out var packedBinding)
                        || !TryReadUInt32(record, ref endOffset, out var packedInfo)
                        || nativeBindingIndex < 0
                        || nativeBindingIndex > ushort.MaxValue
                        || !seenBindingIndices.Add(nativeBindingIndex)
                        || descriptorType < 0
                        || descriptorType > 9)
                    {
                        return false;
                    }

                    bindings.Add(new EndfieldShaderParameterBinding
                    {
                        Name = bindingName,
                        BindingIndex = nativeBindingIndex,
                        DescriptorType = descriptorType,
                        PackedBinding = packedBinding,
                        PackedInfo = packedInfo,
                    });
                }

                if (bindings.Count == 0
                        ? maxBindingIndex != -1
                        : bindings.Max(binding => binding.BindingIndex) != maxBindingIndex)
                {
                    return false;
                }

                descriptorSets.Add(new EndfieldShaderParameterSet
                {
                    Name = setName,
                    SetId = setId,
                    MaxBindingIndex = maxBindingIndex,
                    Bindings = bindings,
                });
            }

            return true;
        }

        private static bool TryReadAlignedString(byte[] record, ref int offset, out string value,
            bool allowEmpty = false)
        {
            value = string.Empty;
            if (!TryReadInt32(record, ref offset, out var length)
                || length < 0
                || length > MaxNameLength
                || offset > record.Length - length)
            {
                return false;
            }

            try
            {
                value = StrictUtf8.GetString(record, offset, length);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            if ((string.IsNullOrWhiteSpace(value) && !(allowEmpty && value.Length == 0))
                || value.Any(ch => char.IsControl(ch)))
            {
                return false;
            }
            offset = checked((offset + length + 3) & ~3);
            return offset <= record.Length;
        }

        private static bool TryReadInt32(byte[] record, ref int offset, out int value)
        {
            value = 0;
            if (offset < 0 || offset > record.Length - sizeof(int))
            {
                return false;
            }
            value = BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(offset, sizeof(int)));
            offset += sizeof(int);
            return true;
        }

        private static bool TryReadUInt32(byte[] record, ref int offset, out uint value)
        {
            value = 0;
            if (offset < 0 || offset > record.Length - sizeof(uint))
            {
                return false;
            }
            value = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(offset, sizeof(uint)));
            offset += sizeof(uint);
            return true;
        }
    }

    public class ShaderSubProgram
    {
        private int m_Version;
        public ShaderGpuProgramType m_ProgramType;
        public string[] m_Keywords;
        public string[] m_LocalKeywords;
        public byte[] m_ProgramCode;
        public EndfieldShaderParameterRecord m_EndfieldParameterRecord;

        public ShaderSubProgram(EndianBinaryReader reader, bool hasUpdatedGpuProgram, int entryLength = -1)
        {
            //LoadGpuProgramFromData
            //201509030 - Unity 5.3
            //201510240 - Unity 5.4
            //201608170 - Unity 5.5
            //201609010 - Unity 5.6, 2017.1 & 2017.2
            //201708220 - Unity 2017.3, Unity 2017.4 & Unity 2018.1
            //201802150 - Unity 2018.2 & Unity 2018.3
            //201806140 - Unity 2019.1~2021.1
            //202012090 - Unity 2021.2
            m_Version = reader.ReadInt32();
            if (m_Version == ShaderConverter.EndfieldShaderSubProgramVersion && entryLength > 0)
            {
                ReadEndfieldSubProgram(reader, entryLength);
                return;
            }
            if (hasUpdatedGpuProgram && m_Version > 201806140)
            {
                m_Version = 201806140;
            }
            m_ProgramType = (ShaderGpuProgramType)reader.ReadInt32();
            reader.BaseStream.Position += 12;
            if (m_Version >= 201608170)
            {
                reader.BaseStream.Position += 4;
            }
            var m_KeywordsSize = reader.ReadInt32();
            m_Keywords = new string[m_KeywordsSize];
            for (int i = 0; i < m_KeywordsSize; i++)
            {
                m_Keywords[i] = reader.ReadAlignedString();
            }
            if (m_Version >= 201806140 && m_Version < 202012090)
            {
                var m_LocalKeywordsSize = reader.ReadInt32();
                m_LocalKeywords = new string[m_LocalKeywordsSize];
                for (int i = 0; i < m_LocalKeywordsSize; i++)
                {
                    m_LocalKeywords[i] = reader.ReadAlignedString();
                }
            }
            m_ProgramCode = reader.ReadUInt8Array();
            reader.AlignStream();

            //TODO
        }

        private void ReadEndfieldSubProgram(EndianBinaryReader reader, int entryLength)
        {
            var recordStart = reader.BaseStream.Position - sizeof(int);
            var recordEnd = recordStart + entryLength;
            if (recordEnd > reader.BaseStream.Length)
            {
                throw new IOException($"Endfield shader record end 0x{recordEnd:X} exceeds stream length 0x{reader.BaseStream.Length:X}");
            }

            m_ProgramType = (ShaderGpuProgramType)reader.ReadInt32();
            m_Keywords = Array.Empty<string>();
            m_LocalKeywords = Array.Empty<string>();
            m_ProgramCode = Array.Empty<byte>();

            reader.BaseStream.Position += 16;
            if (!IsEndfieldNativeProgramType(m_ProgramType))
            {
                reader.BaseStream.Position = recordStart;
                var record = reader.ReadBytes(entryLength);
                EndfieldShaderParameterRecord.TryParse(record, out m_EndfieldParameterRecord);
                reader.BaseStream.Position = recordEnd;
                return;
            }

            var keywordCount = ReadBoundedCount(reader, recordEnd, "shader keyword count");
            if (keywordCount > 1024)
            {
                throw new IOException($"Endfield shader keyword count {keywordCount} is not plausible");
            }
            m_Keywords = new string[keywordCount];
            for (int i = 0; i < keywordCount; i++)
            {
                m_Keywords[i] = reader.ReadAlignedString();
                if (reader.BaseStream.Position > recordEnd)
                {
                    throw new IOException($"Endfield shader keyword {i} read past record end 0x{recordEnd:X}");
                }
            }

            var programCodeLength = ReadBoundedCount(reader, recordEnd, "shader program code length");
            if (programCodeLength > recordEnd - reader.BaseStream.Position)
            {
                throw new IOException($"Endfield shader program code length {programCodeLength} exceeds record remainder {recordEnd - reader.BaseStream.Position}");
            }
            m_ProgramCode = reader.ReadBytes(programCodeLength);
            reader.BaseStream.Position = recordEnd;
        }

        private static int ReadBoundedCount(EndianBinaryReader reader, long recordEnd, string fieldName)
        {
            if (recordEnd - reader.BaseStream.Position < sizeof(int))
            {
                throw new IOException($"Endfield {fieldName} has no room for int32 at 0x{reader.BaseStream.Position:X}");
            }

            var value = reader.ReadInt32();
            if (value < 0)
            {
                throw new IOException($"Endfield {fieldName} is negative: {value}");
            }
            return value;
        }

        private static bool IsEndfieldNativeProgramType(ShaderGpuProgramType programType)
        {
            return programType == ShaderGpuProgramType.SPIRV || ShaderConverter.IsEndfieldD3D11ProgramType(programType);
        }

        private static bool ShouldAppendProgramBody(StringBuilder sb, string bodyKind)
        {
            var context = ShaderConverter.CurrentExportContext;
            if (context == null || context.CanAppendProgramBody)
            {
                return true;
            }

            context.AppendProgramBodySkipped(sb, bodyKind);
            return false;
        }

        private static void AppendProgramBody(StringBuilder sb, string body, string bodyKind)
        {
            var context = ShaderConverter.CurrentExportContext;
            if (context == null)
            {
                sb.Append(body);
                return;
            }

            context.AppendProgramBody(sb, body, bodyKind);
        }

        private static void WriteBytecodeSidecar(
            StringBuilder sb,
            string kind,
            string extension,
            ReadOnlySpan<byte> data,
            string metadataJson = null,
            string encoding = null,
            int? sourceOffset = null,
            int? sourceSize = null)
        {
            ShaderConverter.CurrentExportContext?.WriteBytecodeSidecar(
                sb,
                kind,
                extension,
                data,
                metadataJson,
                encoding,
                sourceOffset,
                sourceSize);
        }

        private static string AddDecodedProgramStageMetadata(
            string metadataJson,
            ReadOnlySpan<byte> bytecode,
            string encoding)
        {
            if (string.IsNullOrEmpty(metadataJson))
            {
                return metadataJson;
            }

            var decodedStage = encoding == "DXBC"
                ? TryGetDxbcProgramStage(bytecode)
                : string.Empty;
            if (string.IsNullOrEmpty(decodedStage))
            {
                return metadataJson;
            }

            try
            {
                var root = JsonNode.Parse(metadataJson)?.AsObject();
                if (root == null)
                {
                    return metadataJson;
                }
                root["DecodedProgramStage"] = decodedStage;
                root["DecodedProgramEncoding"] = encoding;
                return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
            }
            catch (JsonException)
            {
                return metadataJson;
            }
        }

        internal static string TryGetDxbcProgramStage(ReadOnlySpan<byte> bytecode)
        {
            const uint DxbcMagic = 0x43425844; // DXBC
            const uint ShdrFourCc = 0x52444853; // SHDR
            const uint ShexFourCc = 0x58454853; // SHEX
            if (bytecode.Length < 32
                || BinaryPrimitives.ReadUInt32LittleEndian(bytecode) != DxbcMagic)
            {
                return string.Empty;
            }

            var totalLength = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.Slice(24, 4));
            if (totalLength != (uint)bytecode.Length)
            {
                return string.Empty;
            }

            var chunkCount = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.Slice(28, 4));
            if (chunkCount > (uint)((bytecode.Length - 32) / 4))
            {
                return string.Empty;
            }

            var chunkTableEnd = 32 + checked((int)chunkCount * 4);
            var chunks = new List<(int Offset, uint Size, uint FourCc)>();
            for (uint index = 0; index < chunkCount; index++)
            {
                var tableOffset = 32 + checked((int)index * 4);
                var chunkOffset = BinaryPrimitives.ReadUInt32LittleEndian(
                    bytecode.Slice(tableOffset, 4));
                if (chunkOffset < (uint)chunkTableEnd
                    || chunkOffset > (uint)(bytecode.Length - 12))
                {
                    return string.Empty;
                }

                var chunkStart = (int)chunkOffset;
                var chunkRemaining = bytecode.Length - chunkStart;
                var fourCc = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.Slice(chunkStart, 4));
                var chunkSize = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.Slice(chunkStart + 4, 4));
                if (chunkSize < 4 || chunkSize > (uint)(chunkRemaining - 8))
                {
                    return string.Empty;
                }

                chunks.Add((chunkStart, chunkSize, fourCc));
            }

            foreach (var chunk in chunks)
            {
                if (chunk.FourCc != ShdrFourCc && chunk.FourCc != ShexFourCc)
                {
                    continue;
                }

                var versionToken = BinaryPrimitives.ReadUInt32LittleEndian(bytecode.Slice(chunk.Offset + 8, 4));
                return (versionToken >> 16) switch
                {
                    0 => "fragment",
                    1 => "vertex",
                    2 => "geometry",
                    3 => "hull",
                    4 => "domain",
                    5 => "compute",
                    _ => string.Empty,
                };
            }

            return string.Empty;
        }

        private static bool HasBytecodeSidecarRoot()
        {
            return ShaderConverter.CurrentExportContext?.HasBytecodeSidecarRoot == true;
        }

        public string Export(string metadataJson = null)
        {
            var sb = new StringBuilder();
            if (m_Keywords.Length > 0)
            {
                sb.Append("Keywords { ");
                foreach (string keyword in m_Keywords)
                {
                    sb.Append($"\"{keyword}\" ");
                }
                sb.Append("}\n");
            }
            if (m_LocalKeywords != null && m_LocalKeywords.Length > 0)
            {
                sb.Append("Local Keywords { ");
                foreach (string keyword in m_LocalKeywords)
                {
                    sb.Append($"\"{keyword}\" ");
                }
                sb.Append("}\n");
            }

            sb.Append("\"");
            if (m_ProgramCode.Length > 0)
            {
                switch (m_ProgramType)
                {
                    case ShaderGpuProgramType.GLLegacy:
                    case ShaderGpuProgramType.GLES31AEP:
                    case ShaderGpuProgramType.GLES31:
                    case ShaderGpuProgramType.GLES3:
                    case ShaderGpuProgramType.GLES:
                    case ShaderGpuProgramType.GLCore32:
                    case ShaderGpuProgramType.GLCore41:
                    case ShaderGpuProgramType.GLCore43:
                        sb.Append($"// hash: {ComputeHash64(m_ProgramCode):x8}\n");
                        AppendProgramBody(sb, Encoding.UTF8.GetString(m_ProgramCode), "shader source");
                        break;
                    case ShaderGpuProgramType.DX9VertexSM20:
                    case ShaderGpuProgramType.DX9VertexSM30:
                    case ShaderGpuProgramType.DX9PixelSM20:
                    case ShaderGpuProgramType.DX9PixelSM30:
                        {
                            try
                            {
                                var programCodeSpan = m_ProgramCode.AsSpan();
                                var disassembly = DisassembleDxbc(programCodeSpan);

                                sb.Append($"// hash: {ComputeHash64(programCodeSpan):x8}\n");
                                AppendProgramBody(sb, disassembly, "D3D disassembly");
                            }
                            catch (Exception e)
                            {
                                sb.Append($"// disassembly error {e.Message}\n");
                            }

                            break;
                        }
                    case ShaderGpuProgramType.DX10Level9Vertex:
                    case ShaderGpuProgramType.DX10Level9Pixel:
                    case ShaderGpuProgramType.DX11VertexSM40:
                    case ShaderGpuProgramType.DX11VertexSM50:
                    case ShaderGpuProgramType.DX11PixelSM40:
                    case ShaderGpuProgramType.DX11PixelSM50:
                    case ShaderGpuProgramType.DX11GeometrySM40:
                    case ShaderGpuProgramType.DX11GeometrySM50:
                    case ShaderGpuProgramType.DX11HullSM50:
                    case ShaderGpuProgramType.DX11DomainSM50:
                        {
                            int type = m_ProgramCode[0];
                            int start = 1;
                            if (type > 0)
                            {
                                if (type == 1)
                                {
                                    start = 6;
                                }
                                else if (type == 2)
                                {
                                    start = 38;
                                }
                            }

                            var buffSpan = m_ProgramCode.AsSpan(start);

                            sb.Append($"// hash: {ComputeHash64(buffSpan):x8}\n");
                            WriteBytecodeSidecar(
                                sb,
                                "d3d_program",
                                ".dxbc",
                                buffSpan,
                                AddDecodedProgramStageMetadata(metadataJson, buffSpan, "DXBC"),
                                "DXBC",
                                start,
                                buffSpan.Length);
                            try
                            {
                                HLSLDecompiler.DecompileShader(buffSpan.ToArray(), buffSpan.Length, out var hlslText);
                                AppendProgramBody(sb, hlslText, "HLSL decompile");
                            }
                            catch (Exception e)
                            {
                                Logger.Verbose($"Decompile error {e.Message}");
                                Logger.Verbose($"Attempting to disassemble...");

                                try
                                {
                                    var disassembly = DisassembleDxbc(buffSpan);
                                    AppendProgramBody(sb, disassembly, "D3D disassembly");
                                }
                                catch (Exception ex)
                                {
                                    sb.Append($"// decompile/disassembly error {ex.Message}\n");
                                }
                            }
                            break;
                        }
                    case var _ when ShaderConverter.IsEndfieldD3D11ProgramType(m_ProgramType):
                        {
                            var snippets = EnumerateEndfieldD3D11Snippets(m_ProgramCode);
                            if (snippets.Count == 0)
                            {
                                sb.Append($"// hash: {ComputeHash64(m_ProgramCode):x8}\n");
                                sb.Append("// Endfield D3D11 payload did not contain a DXBC snippet.\n");
                            }
                            for (int i = 0; i < snippets.Count; i++)
                            {
                                var (offset, size) = snippets[i];
                                var snippet = m_ProgramCode.AsSpan(offset, size);
                                sb.Append($"// Endfield DXBC snippet {i}: offset 0x{offset:X}, size 0x{size:X}\n");
                                WriteBytecodeSidecar(
                                    sb,
                                    $"endfield_dxbc_{i}",
                                    ".dxbc",
                                    snippet,
                                    AddDecodedProgramStageMetadata(metadataJson, snippet, "DXBC"),
                                    "DXBC",
                                    offset,
                                    size);
                                AppendD3D11Disassembly(sb, snippet);
                            }
                            break;
                        }
                    case ShaderGpuProgramType.MetalVS:
                    case ShaderGpuProgramType.MetalFS:
                        sb.Append($"// hash: {ComputeHash64(m_ProgramCode):x8}\n");
                        using (var reader = new EndianBinaryReader(new MemoryStream(m_ProgramCode), EndianType.LittleEndian))
                        {
                            var fourCC = reader.ReadUInt32();
                            if (fourCC == 0xf00dcafe)
                            {
                                int offset = reader.ReadInt32();
                                reader.BaseStream.Position = offset;
                            }
                            var entryName = reader.ReadStringToNull();
                            var buff = reader.ReadBytes((int)(reader.BaseStream.Length - reader.BaseStream.Position));
                            AppendProgramBody(sb, Encoding.UTF8.GetString(buff), "Metal shader source");
                        }
                        break;
                    case ShaderGpuProgramType.SPIRV:
                        {
                            var snippets = EnumerateEndfieldSpirVSnippets(m_ProgramCode);
                            if (snippets.Count > 0)
                            {
                                for (int i = 0; i < snippets.Count; i++)
                                {
                                    var (offset, size) = snippets[i];
                                    sb.Append($"// Endfield SMOL-V snippet {i}: offset 0x{offset:X}, size 0x{size:X}\n");
                                    var smolvSnippet = m_ProgramCode.AsSpan(offset, size);
                                    WriteBytecodeSidecar(
                                        sb,
                                        $"endfield_smolv_{i}",
                                        ".smolv",
                                        smolvSnippet,
                                        metadataJson,
                                        "SMOL-V",
                                        offset,
                                        size);
                                    try
                                    {
                                        var snippetProgram = BuildSingleSpirVSnippetProgram(m_ProgramCode, offset, size);
                                        sb.Append($"// hash: {ComputeHash64(snippetProgram):x8}\n");
                                        if (HasBytecodeSidecarRoot())
                                        {
                                            var spirvSnippet = SmolvDecoder.Decode(smolvSnippet.ToArray());
                                            if (spirvSnippet != null && spirvSnippet.Length > 0)
                                            {
                                                WriteBytecodeSidecar(
                                                    sb,
                                                    $"endfield_spirv_{i}",
                                                    ".spv",
                                                    spirvSnippet,
                                                    metadataJson,
                                                    "SPIR-V",
                                                    offset,
                                                    size);
                                            }
                                        }
                                        if (ShouldAppendProgramBody(sb, "SPIR-V disassembly"))
                                        {
                                            AppendProgramBody(sb, SpirVShaderConverter.Convert(snippetProgram), "SPIR-V disassembly");
                                        }
                                    }
                                    catch (Exception e)
                                    {
                                        sb.Append($"// disassembly error {e.Message}\n");
                                    }
                                }
                            }
                            else
                            {
                                try
                                {
                                    sb.Append($"// hash: {ComputeHash64(m_ProgramCode):x8}\n");
                                    WriteBytecodeSidecar(
                                        sb,
                                        "spirv_program",
                                        ".spv",
                                        m_ProgramCode,
                                        metadataJson,
                                        "SPIR-V",
                                        0,
                                        m_ProgramCode.Length);
                                    if (ShouldAppendProgramBody(sb, "SPIR-V disassembly"))
                                    {
                                        AppendProgramBody(sb, SpirVShaderConverter.Convert(m_ProgramCode), "SPIR-V disassembly");
                                    }
                                }
                                catch (Exception e)
                                {
                                    sb.Append($"// disassembly error {e.Message}\n");
                                }
                            }
                            break;
                        }
                    case ShaderGpuProgramType.ConsoleVS:
                    case ShaderGpuProgramType.ConsoleFS:
                    case ShaderGpuProgramType.ConsoleHS:
                    case ShaderGpuProgramType.ConsoleDS:
                    case ShaderGpuProgramType.ConsoleGS:
                        sb.Append($"//hash: {ComputeHash64(m_ProgramCode):x8}\n");
                        AppendProgramBody(sb, Encoding.UTF8.GetString(m_ProgramCode), "shader source");
                        break;
                    default:
                        sb.Append($"//hash: {ComputeHash64(m_ProgramCode):x8}\n");
                        sb.Append($"//shader disassembly not supported on {m_ProgramType}");
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }
        internal static List<(int Offset, int Size)> EnumerateEndfieldD3D11Snippets(byte[] programCode)
        {
            var snippets = new List<(int Offset, int Size)>();
            if (programCode == null || programCode.Length < 8)
            {
                return snippets;
            }

            var minOffset = programCode.Length;
            for (var offset = 4; offset <= programCode.Length - 8 && offset < minOffset; offset += 8)
            {
                var codeOffset = BitConverter.ToInt32(programCode, offset);
                var codeSize = BitConverter.ToInt32(programCode, offset + 4);
                if (codeOffset <= 0 || codeSize <= 0)
                {
                    break;
                }
                if (codeOffset >= programCode.Length || codeSize > programCode.Length - codeOffset)
                {
                    break;
                }

                if (codeOffset < minOffset)
                {
                    minOffset = codeOffset;
                }
                if (IsDxbc(programCode, codeOffset))
                {
                    snippets.Add((codeOffset, codeSize));
                }
            }

            if (snippets.Count == 0)
            {
                for (var offset = 0; offset <= programCode.Length - 4; offset++)
                {
                    if (!IsDxbc(programCode, offset))
                    {
                        continue;
                    }

                    if (offset > programCode.Length - 28)
                    {
                        continue;
                    }

                    var codeSize = BitConverter.ToInt32(programCode, offset + 24);
                    if (codeSize > 0 && codeSize <= programCode.Length - offset)
                    {
                        snippets.Add((offset, codeSize));
                    }
                }
            }

            return snippets;
        }

        internal static List<(int Offset, int Size)> EnumerateEndfieldSpirVSnippets(byte[] programCode)
        {
            var snippets = new List<(int Offset, int Size)>();
            if (programCode == null || programCode.Length < 8)
            {
                return snippets;
            }

            var minOffset = programCode.Length;
            for (var offset = 4; offset <= programCode.Length - 8 && offset < minOffset; offset += 8)
            {
                var codeOffset = BitConverter.ToInt32(programCode, offset);
                var codeSize = BitConverter.ToInt32(programCode, offset + 4);
                if (codeOffset <= 0 || codeSize <= 0)
                {
                    break;
                }
                if (codeOffset >= programCode.Length || codeSize > programCode.Length - codeOffset)
                {
                    break;
                }

                if (codeOffset < minOffset)
                {
                    minOffset = codeOffset;
                }
                if (IsSmolv(programCode, codeOffset))
                {
                    snippets.Add((codeOffset, codeSize));
                }
            }
            return snippets;
        }

        private static byte[] BuildSingleSpirVSnippetProgram(byte[] programCode, int offset, int size)
        {
            var output = new byte[12 + size];
            Buffer.BlockCopy(programCode, 0, output, 0, sizeof(int));
            BitConverter.GetBytes(12).CopyTo(output, 4);
            BitConverter.GetBytes(size).CopyTo(output, 8);
            Buffer.BlockCopy(programCode, offset, output, 12, size);
            return output;
        }

        private static bool IsSmolv(byte[] data, int offset)
        {
            return data != null
                && offset >= 0
                && offset <= data.Length - 4
                && data[offset] == (byte)'L'
                && data[offset + 1] == (byte)'O'
                && data[offset + 2] == (byte)'M'
                && data[offset + 3] == (byte)'S';
        }
        private static bool IsDxbc(byte[] data, int offset)
        {
            return data != null
                && offset >= 0
                && offset <= data.Length - 4
                && data[offset] == (byte)'D'
                && data[offset + 1] == (byte)'X'
                && data[offset + 2] == (byte)'B'
                && data[offset + 3] == (byte)'C';
        }

        private void AppendD3D11Disassembly(StringBuilder sb, ReadOnlySpan<byte> byteCode)
        {
            var byteCodeArray = byteCode.ToArray();
            var byteCodeSpan = byteCodeArray.AsSpan();
            sb.Append($"// hash: {ComputeHash64(byteCodeSpan):x8}\n");
            if (!ShouldAppendProgramBody(sb, "Endfield DXBC HLSL decompile"))
            {
                return;
            }
            try
            {
                HLSLDecompiler.DecompileShader(byteCodeArray, byteCodeArray.Length, out var hlslText);
                AppendProgramBody(sb, hlslText, "Endfield DXBC HLSL decompile");
            }
            catch (Exception e)
            {
                sb.Append($"// HLSL decompile unavailable: {e.Message}\n");
                sb.Append("// DXBC container was parsed and preserved by offset/size/hash above.\n");
            }
        }
        /// <summary>
        /// D3D disassembly of a DXBC/SM2-3 program. The buffer is pinned and its
        /// address passed: handing <c>span.GetPinnableReference()</c> to
        /// <c>Compiler.Disassemble</c> binds the <c>IntPtr</c> overload with the
        /// first byte's value as the pointer and crashes with an access violation.
        /// </summary>
        private static unsafe string DisassembleDxbc(ReadOnlySpan<byte> code)
        {
            fixed (byte* pointer = code)
            {
                using var blob = Compiler.Disassemble((IntPtr)pointer, new PointerUSize((ulong)code.Length), DisasmFlags.None, "");
                return blob.AsString();
            }
        }

        public ulong ComputeHash64(Span<byte> data)
        {
            ulong hval = 0;
            foreach (var b in data)
            {
                hval *= 0x100000001B3;
                hval ^= b;
            }
            return hval;
        }
    }

    public static class HLSLDecompiler
    {
        private const string DLL_NAME = "HLSLDecompiler";
        static HLSLDecompiler()
        {
            DllLoader.PreloadDll(DLL_NAME);
        }
        public static void DecompileShader(byte[] shaderByteCode, int shaderByteCodeSize, out string hlslText)
        {
            var code = Decompile(shaderByteCode, shaderByteCodeSize, out var shaderText, out var shaderTextSize);
            if (code != 0)
            {
                throw new Exception($"Unable to decompile shader, Error code: {code}");
            }

            hlslText = Marshal.PtrToStringAnsi(shaderText, shaderTextSize);
            Marshal.FreeHGlobal(shaderText);
        }

        #region importfunctions

        [DllImport(DLL_NAME, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Decompile(byte[] shaderByteCode, int shaderByteCodeSize, out IntPtr shaderText, out int shaderTextSize);

        #endregion
    }
}
