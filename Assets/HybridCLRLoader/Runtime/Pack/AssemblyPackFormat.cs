using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Nova.HybridCLRLoader
{
    public enum AssemblyPackKind : byte
    {
        Unknown = 0,
        AotMetadata = 1,
        HotUpdate = 2
    }

    [Flags]
    public enum AssemblyPackFlags : byte
    {
        None = 0,
        DeflateCompressed = 1 << 0
    }

    public enum AssemblyPackErrorCode
    {
        EmptyOrTooShort,
        InvalidMagic,
        UnsupportedVersion,
        KindMismatch,
        CorruptedManifest,
        CorruptedPayload,
        EntryOutOfBounds,
        HashMismatch
    }

    public sealed class AssemblyPackException : IOException
    {
        public AssemblyPackErrorCode ErrorCode { get; }

        public AssemblyPackException(AssemblyPackErrorCode errorCode, string message, Exception innerException = null)
            : base(message, innerException)
        {
            ErrorCode = errorCode;
        }
    }

    /// <summary>
    /// 单文件程序集容器（.bin）内的清单头（UTF-8 JSON 序列化）。
    /// 不包含资源版本号（版本完全交由 VFS 管理），仅描述当前包内程序集的装配顺序与校验信息。
    /// </summary>
    [Serializable]
    public sealed class AssemblyPackManifest
    {
        public string packKind = string.Empty;
        public string buildTarget = string.Empty;
        public bool developmentBuild;
        public string buildTimeUtc = string.Empty;
        public string entryScenePathOverride = string.Empty;
        public bool invokeRuntimeInitializeOnLoad = true;
        public List<AssemblyPackEntry> entries = new List<AssemblyPackEntry>();
    }

    [Serializable]
    public sealed class AssemblyPackEntry
    {
        public string assemblyName = string.Empty;
        public int dllOffset;
        public int dllLength;
        public string dllSha256 = string.Empty;
        public int pdbOffset;
        public int pdbLength;
        public string pdbSha256 = string.Empty;
    }

    /// <summary>
    /// 仅读取容器头得到的轻量元数据（不解压负载字节，供检视器与构建体检器秒读）。
    /// </summary>
    public sealed class AssemblyPackHeader
    {
        public ushort FormatVersion { get; }
        public AssemblyPackKind Kind { get; }
        public AssemblyPackFlags Flags { get; }
        public AssemblyPackManifest Manifest { get; }
        public int StoredPayloadLength { get; }
        public long TotalFileLength { get; }

        public bool IsCompressed => (Flags & AssemblyPackFlags.DeflateCompressed) != 0;

        public long EstimatedRawPayloadLength
        {
            get
            {
                long total = 0;
                if (Manifest?.entries == null)
                    return 0;
                for (int i = 0; i < Manifest.entries.Count; i++)
                {
                    AssemblyPackEntry e = Manifest.entries[i];
                    total += Math.Max(0, e.dllLength) + Math.Max(0, e.pdbLength);
                }
                return total;
            }
        }

        public AssemblyPackHeader(
            ushort formatVersion,
            AssemblyPackKind kind,
            AssemblyPackFlags flags,
            AssemblyPackManifest manifest,
            int storedPayloadLength,
            long totalFileLength)
        {
            FormatVersion = formatVersion;
            Kind = kind;
            Flags = flags;
            Manifest = manifest ?? throw new ArgumentNullException(nameof(manifest));
            StoredPayloadLength = storedPayloadLength;
            TotalFileLength = totalFileLength;
        }
    }

    public sealed class AssemblyPackData
    {
        public AssemblyPackHeader Header { get; }
        public AssemblyPackKind Kind => Header.Kind;
        public AssemblyPackManifest Manifest => Header.Manifest;
        public byte[] Payload { get; }

        public AssemblyPackData(AssemblyPackHeader header, byte[] payload)
        {
            Header = header ?? throw new ArgumentNullException(nameof(header));
            Payload = payload ?? Array.Empty<byte>();
        }

        public byte[] ExtractDllBytes(AssemblyPackEntry entry, bool verifyHash = true)
        {
            if (entry == null)
                throw new ArgumentNullException(nameof(entry));
            return ExtractSlice(entry.dllOffset, entry.dllLength, verifyHash ? entry.dllSha256 : null, entry.assemblyName + ".dll");
        }

        public byte[] ExtractPdbBytes(AssemblyPackEntry entry, bool verifyHash = true)
        {
            if (entry == null || entry.pdbLength <= 0)
                return null;
            return ExtractSlice(entry.pdbOffset, entry.pdbLength, verifyHash ? entry.pdbSha256 : null, entry.assemblyName + ".pdb");
        }

        /// <summary>
        /// 校验容器内全部 DLL 与 PDB 条目的边界及 SHA256 完整性。
        /// </summary>
        public void VerifyAllEntries()
        {
            for (int i = 0; i < Manifest.entries.Count; i++)
            {
                AssemblyPackEntry entry = Manifest.entries[i];
                ExtractDllBytes(entry, verifyHash: true);
                if (entry.pdbLength > 0)
                    ExtractPdbBytes(entry, verifyHash: true);
            }
        }

        private byte[] ExtractSlice(int offset, int length, string expectedSha256, string label)
        {
            if (offset < 0 || length < 0 || offset + length > Payload.Length)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.EntryOutOfBounds,
                    $"[HybridCLRLoader] 容器数据越界：{label} (offset={offset}, len={length}, payload={Payload.Length})");
            }

            byte[] buffer = new byte[length];
            if (length > 0)
                Buffer.BlockCopy(Payload, offset, buffer, 0, length);

            if (!string.IsNullOrEmpty(expectedSha256))
            {
                string actual = AssemblyPackFormat.ComputeSha256Hex(buffer);
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new AssemblyPackException(
                        AssemblyPackErrorCode.HashMismatch,
                        $"[HybridCLRLoader] 容器条目 SHA256 校验失败：{label} (expected={expectedSha256}, actual={actual})");
                }
            }

            return buffer;
        }
    }

    /// <summary>
    /// 极简二进制单文件程序集容器编解码器（零第三方依赖，兼容 IL2CPP）：
    /// [Magic 4B: "HCLK"] [FormatVersion 2B] [Kind 1B] [Flags 1B]
    /// [ManifestJsonLen 4B] [ManifestJson UTF8]
    /// [PayloadLen 4B] [Payload (Raw or Deflate)]
    /// </summary>
    public static class AssemblyPackFormat
    {
        public static readonly byte[] Magic = { (byte)'H', (byte)'C', (byte)'L', (byte)'K' };
        public const ushort CurrentVersion = 1;
        public const string DefaultAotMetadataRelativePath = "Nova/HybridCLR/aot_metadata.bin";
        public const string DefaultHotUpdatePackVfsPath = "Default/Hotfix/hotfix_code";

        public static byte[] Write(
            AssemblyPackKind kind,
            AssemblyPackManifest manifest,
            byte[] rawPayload,
            bool compress = true)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));
            rawPayload ??= Array.Empty<byte>();
            manifest.entries ??= new List<AssemblyPackEntry>();
            manifest.packKind = kind.ToString();

            string manifestJson = UnityEngine.JsonUtility.ToJson(manifest);
            byte[] manifestBytes = Encoding.UTF8.GetBytes(manifestJson);

            AssemblyPackFlags flags = compress ? AssemblyPackFlags.DeflateCompressed : AssemblyPackFlags.None;
            byte[] payloadToWrite = compress ? CompressDeflate(rawPayload) : rawPayload;

            using (var ms = new MemoryStream(16 + manifestBytes.Length + payloadToWrite.Length))
            using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                bw.Write(Magic);
                bw.Write(CurrentVersion);
                bw.Write((byte)kind);
                bw.Write((byte)flags);
                bw.Write(manifestBytes.Length);
                bw.Write(manifestBytes);
                bw.Write(payloadToWrite.Length);
                bw.Write(payloadToWrite);
                bw.Flush();
                return ms.ToArray();
            }
        }

        /// <summary>
        /// 仅读取容器头与清单元数据（不解压负载字节）。
        /// </summary>
        public static AssemblyPackHeader ReadHeaderOnly(byte[] packBytes, AssemblyPackKind expectedKind = AssemblyPackKind.Unknown)
        {
            if (packBytes == null || packBytes.Length < 16)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.EmptyOrTooShort,
                    "[HybridCLRLoader] 程序集容器数据为空或长度不足（至少 16 字节）。");
            }

            using (var ms = new MemoryStream(packBytes, writable: false))
                return ReadHeaderOnly(ms, expectedKind);
        }

        /// <summary>
        /// 从流中仅读取容器头与清单元数据（不解压负载字节）。
        /// </summary>
        public static AssemblyPackHeader ReadHeaderOnly(Stream stream, AssemblyPackKind expectedKind = AssemblyPackKind.Unknown)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));

            long totalLength = stream.CanSeek ? stream.Length : -1L;
            if (stream.CanSeek && stream.Length - stream.Position < 16)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.EmptyOrTooShort,
                    "[HybridCLRLoader] 程序集容器流长度不足（至少 16 字节）。");
            }

            using (var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
                return ReadHeaderCore(br, stream, totalLength, expectedKind);
        }

        public static AssemblyPackData Read(byte[] packBytes, AssemblyPackKind expectedKind = AssemblyPackKind.Unknown)
        {
            if (packBytes == null || packBytes.Length < 16)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.EmptyOrTooShort,
                    "[HybridCLRLoader] 程序集容器数据为空或长度不足（至少 16 字节）。");
            }

            using (var ms = new MemoryStream(packBytes, writable: false))
            using (var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true))
            {
                AssemblyPackHeader header = ReadHeaderCore(br, ms, packBytes.Length, expectedKind);

                if (header.StoredPayloadLength < 0 || ms.Position + header.StoredPayloadLength > ms.Length)
                {
                    throw new AssemblyPackException(
                        AssemblyPackErrorCode.CorruptedPayload,
                        $"[HybridCLRLoader] 程序集容器负载长度非法：declared={header.StoredPayloadLength}, remaining={ms.Length - ms.Position}。");
                }

                byte[] storedPayload = br.ReadBytes(header.StoredPayloadLength);
                if (storedPayload.Length != header.StoredPayloadLength)
                {
                    throw new AssemblyPackException(
                        AssemblyPackErrorCode.CorruptedPayload,
                        "[HybridCLRLoader] 程序集容器负载读取不完整。");
                }

                byte[] rawPayload;
                if (header.IsCompressed)
                {
                    try
                    {
                        rawPayload = DecompressDeflate(storedPayload);
                    }
                    catch (Exception ex)
                    {
                        throw new AssemblyPackException(
                            AssemblyPackErrorCode.CorruptedPayload,
                            $"[HybridCLRLoader] 程序集容器 Deflate 解压失败：{ex.Message}",
                            ex);
                    }
                }
                else
                {
                    rawPayload = storedPayload;
                }

                return new AssemblyPackData(header, rawPayload);
            }
        }

        private static AssemblyPackHeader ReadHeaderCore(
            BinaryReader br,
            Stream stream,
            long totalLength,
            AssemblyPackKind expectedKind)
        {
            byte[] magic = br.ReadBytes(4);
            if (magic.Length < 4)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.EmptyOrTooShort,
                    "[HybridCLRLoader] 程序集容器头不完整。");
            }

            for (int i = 0; i < 4; i++)
            {
                if (magic[i] != Magic[i])
                {
                    throw new AssemblyPackException(
                        AssemblyPackErrorCode.InvalidMagic,
                        "[HybridCLRLoader] 非法程序集容器头（Magic 不匹配）。");
                }
            }

            ushort version = br.ReadUInt16();
            if (version != CurrentVersion)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.UnsupportedVersion,
                    $"[HybridCLRLoader] 不支持的容器格式版本：{version}（当前支持 {CurrentVersion}）。");
            }

            var kind = (AssemblyPackKind)br.ReadByte();
            if (expectedKind != AssemblyPackKind.Unknown && kind != expectedKind)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.KindMismatch,
                    $"[HybridCLRLoader] 程序集容器类型不匹配：期望 {expectedKind}，实际 {kind}。");
            }

            var flags = (AssemblyPackFlags)br.ReadByte();
            int manifestLen = br.ReadInt32();
            if (manifestLen < 0 || (stream.CanSeek && stream.Position + manifestLen + 4 > stream.Length))
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.CorruptedManifest,
                    $"[HybridCLRLoader] 程序集容器清单长度非法：{manifestLen}。");
            }

            byte[] manifestBytes = br.ReadBytes(manifestLen);
            if (manifestBytes.Length != manifestLen)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.CorruptedManifest,
                    "[HybridCLRLoader] 程序集容器清单读取不完整。");
            }

            AssemblyPackManifest manifest;
            try
            {
                string manifestJson = Encoding.UTF8.GetString(manifestBytes);
                manifest = UnityEngine.JsonUtility.FromJson<AssemblyPackManifest>(manifestJson);
            }
            catch (Exception ex)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.CorruptedManifest,
                    $"[HybridCLRLoader] 程序集容器清单 JSON 解析失败：{ex.Message}",
                    ex);
            }

            if (manifest == null)
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.CorruptedManifest,
                    "[HybridCLRLoader] 程序集容器清单反序列化为空。");
            }

            manifest.entries ??= new List<AssemblyPackEntry>();
            int storedPayloadLen = br.ReadInt32();
            if (storedPayloadLen < 0 || (stream.CanSeek && stream.Position + storedPayloadLen > stream.Length))
            {
                throw new AssemblyPackException(
                    AssemblyPackErrorCode.CorruptedPayload,
                    $"[HybridCLRLoader] 程序集容器负载长度声明非法：{storedPayloadLen}。");
            }

            return new AssemblyPackHeader(version, kind, flags, manifest, storedPayloadLen, totalLength);
        }

        public static string ComputeSha256Hex(byte[] data)
        {
            if (data == null || data.Length == 0)
                return string.Empty;

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                    sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static byte[] CompressDeflate(byte[] input)
        {
            using (var output = new MemoryStream())
            {
                using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true))
                {
                    deflate.Write(input, 0, input.Length);
                }
                return output.ToArray();
            }
        }

        private static byte[] DecompressDeflate(byte[] input)
        {
            using (var source = new MemoryStream(input, writable: false))
            using (var deflate = new DeflateStream(source, CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                deflate.CopyTo(output);
                return output.ToArray();
            }
        }
    }
}
