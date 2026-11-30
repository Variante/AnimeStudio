using AnimeStudio.Endfield;
using AnimeStudio.ShaderRecovery;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SharpGen.Runtime;
using Vortice.D3DCompiler;

namespace AnimeStudio.CLI
{
    /// <summary>
    /// Adds the decoded stage code of an Endfield <c>HGShader</c> to its JSON
    /// export. <see cref="HGShaderCodeArchive"/> owns the archive layout and its
    /// fail-closed checks; this class only publishes the result.
    ///
    /// The JSON gains a <c>$hgShaderCode</c> object (decode status, one entry
    /// per backend package with its archive placement and artifact header
    /// check, one entry per chunk with encoding, sizes, carried hashes and the
    /// SHA256 of the inflated code). Each chunk's reconstructed source is
    /// written beside the JSON as <c>&lt;json&gt;.stages/p{package}_c{chunk}.hlsl</c>:
    /// DXBC through the HLSL decompiler, SPIR-V through SPIRV-Cross (shader
    /// model 5.0, then 6.0 for wave intrinsics). That text is a reconstruction,
    /// not the authored source; the decompiler handles compute shaders only
    /// partly (signature and some declarations need manual fixes), so DXBC
    /// stages also get the D3D compiler's exact disassembly as <c>.asm</c>. With <c>ANIMESTUDIO_EXPORT_SHADER_BYTECODE_SIDECARS</c> set, the
    /// inflated bytecode (<c>.dxbc</c>/<c>.spv</c>) and each package's inflated
    /// reflection artifact (<c>.artifact.bin</c>) are written there too.
    /// </summary>
    internal static class HGShaderStageExport
    {
        public static void Attach(string exportFullPath, AnimeStudio.Object shader, OrderedDictionary typed, bool writeBytecode)
        {
            var decoded = HGShaderCodeArchive.Decode(shader, typed);
            var summary = new OrderedDictionary
            {
                ["status"] = decoded.Status,
                ["resource"] = decoded.ResourceName,
                ["resourceLength"] = decoded.ResourceLength,
                ["archivesTileResource"] = decoded.ArchivesTileResource,
            };
            if (decoded.Detail != null)
            {
                summary["detail"] = decoded.Detail;
                Logger.Warning($"HGShader {shader.assetsFile.fileName}/{shader.m_PathID} stage code not decoded: {decoded.Status}: {decoded.Detail}");
            }

            var stagesDir = exportFullPath + ".stages";
            if (Directory.Exists(stagesDir))
            {
                Directory.Delete(stagesDir, true);
            }

            var packages = new List<object>();
            foreach (var package in decoded.Packages)
            {
                var artifactFile = writeBytecode ? WriteSidecar(stagesDir, $"p{package.Index}.artifact.bin", package.Artifact) : null;
                var chunks = new List<object>();
                foreach (var chunk in package.Chunks)
                {
                    var stem = $"p{chunk.PackageIndex}_c{chunk.ChunkIndex}";
                    var (source, sourceKind) = Reconstruct(chunk.Code, chunk.Encoding);
                    var row = new OrderedDictionary
                    {
                        ["chunk"] = chunk.ChunkIndex,
                        ["programType"] = chunk.ProgramType,
                        ["encoding"] = chunk.Encoding,
                        ["resourceOffset"] = chunk.ResourceOffset,
                        ["compressedSize"] = chunk.CompressedSize,
                        ["codeSize"] = chunk.Code.Length,
                        ["codeSha256"] = ShaderRecoveryContract.ComputeSha256Hex(chunk.Code),
                        ["contentHash"] = chunk.ContentHash,
                        ["serializedContentHash"] = chunk.SerializedContentHash,
                        ["sourceKind"] = sourceKind,
                    };
                    if (source != null)
                    {
                        row["sourceFile"] = WriteSidecar(stagesDir, stem + ".hlsl", ShaderRecoveryContract.Utf8(source));
                    }
                    if (chunk.Encoding == "DXBC" && TryDisassemble(chunk.Code, out var disassembly))
                    {
                        row["disassemblyFile"] = WriteSidecar(stagesDir, stem + ".asm", ShaderRecoveryContract.Utf8(disassembly));
                    }
                    if (writeBytecode)
                    {
                        var extension = chunk.Encoding switch { "DXBC" => ".dxbc", "SPIRV" => ".spv", _ => ".bin" };
                        row["codeFile"] = WriteSidecar(stagesDir, stem + extension, chunk.Code);
                    }
                    chunks.Add(row);
                }
                var packageRow = new OrderedDictionary
                {
                    ["package"] = package.Index,
                    ["programType"] = package.ProgramType,
                    ["compilerPlatform"] = package.CompilerPlatform,
                    ["archiveGuid"] = package.ArchiveGuid,
                    ["archiveOffset"] = package.ArchiveOffset,
                    ["archiveLength"] = package.ArchiveLength,
                    ["artifactSize"] = package.Artifact.Length,
                    ["artifactSha256"] = ShaderRecoveryContract.ComputeSha256Hex(package.Artifact),
                    ["artifactHeaderMatchesPackage"] = package.ArtifactHeaderMatches,
                    ["chunks"] = chunks,
                };
                if (artifactFile != null)
                {
                    packageRow["artifactFile"] = artifactFile;
                }
                packages.Add(packageRow);
            }
            summary["packages"] = packages;

            var index = typed.Contains("$animestudio") ? 1 : 0;
            typed.Insert(index, "$hgShaderCode", summary);
        }

        private static (string Source, string Kind) Reconstruct(byte[] code, string encoding)
        {
            if (encoding == "SPIRV")
            {
                // Shader model 5.0 first; wave intrinsics need 6.0.
                if (SpirvHlslEmitter.TryEmit(code, null, 0, 50, out var hlsl, out var diagnostic)
                    || SpirvHlslEmitter.TryEmit(code, null, 0, 60, out hlsl, out diagnostic))
                {
                    return (hlsl, "spirvCrossHlsl");
                }
                return ($"// SPIRV-Cross failed: {diagnostic}\n", "spirvCrossFailed");
            }
            if (encoding == "DXBC")
            {
                try
                {
                    HLSLDecompiler.DecompileShader(code, code.Length, out var hlsl);
                    return (hlsl, "dxbcDecompile");
                }
                catch (Exception decompileError)
                {
                    // The exact disassembly is written beside it either way.
                    return ($"// HLSL decompile failed: {decompileError.Message}\n", "dxbcDecompileFailed");
                }
            }
            return (null, "unknownEncoding");
        }

        /// <summary>The D3D compiler's disassembly: an exact reading of the DXBC, unlike the decompile.</summary>
        private static bool TryDisassemble(byte[] code, out string text)
        {
            // Pin and pass the array's address. Passing span.GetPinnableReference()
            // binds the IntPtr overload to the first byte's value and crashes.
            var handle = GCHandle.Alloc(code, GCHandleType.Pinned);
            try
            {
                using var blob = Compiler.Disassemble(handle.AddrOfPinnedObject(), new PointerUSize((ulong)code.Length), DisasmFlags.None, "");
                text = blob.AsString();
                return true;
            }
            catch (Exception)
            {
                text = null;
                return false;
            }
            finally
            {
                handle.Free();
            }
        }

        private static string WriteSidecar(string directory, string name, byte[] bytes)
        {
            var path = Path.Combine(directory, name);
            DocumentOutput.EnsureDirectoryFor(path);
            File.WriteAllBytes(path, bytes);
            return Path.GetFileName(directory) + "/" + name;
        }
    }
}
