using K4os.Hash.xxHash;
using Newtonsoft.Json;
using System;
using System.Collections.Specialized;

namespace AnimeStudio
{
    public class Object
    {
        [JsonIgnore]
        public SerializedFile assetsFile;
        [JsonIgnore]
        public ObjectReader reader;
        [JsonIgnore]
        public long m_PathID;
        [JsonIgnore]
        public int[] version;
        [JsonIgnore]
        protected BuildType buildType;
        [JsonIgnore]
        public BuildTarget platform;
        [JsonIgnore]
        public ClassIDType type;
        [JsonIgnore]
        public SerializedType serializedType;
        [JsonIgnore]
        public uint byteSize;

        public virtual string Name => string.Empty;

        public Object(ObjectReader reader)
        {
            this.reader = reader;
            reader.Reset();
            assetsFile = reader.assetsFile;
            type = reader.type;
            m_PathID = reader.m_PathID;
            version = reader.version;
            buildType = reader.buildType;
            platform = reader.platform;
            serializedType = reader.serializedType;
            byteSize = reader.byteSize;  

            Logger.Verbose($"Attempting to read object {type} with {m_PathID} in file {assetsFile.fileName}, starting from offset 0x{reader.byteStart:X8} with size of 0x{byteSize:X8} !!");

            if (platform == BuildTarget.NoTarget)
            {
                var m_ObjectHideFlags = reader.ReadUInt32();
            }
        }

        public string GetHash(bool overrides = false)
        {
            if (type == ClassIDType.Texture2D && overrides)
            {
                var pos = reader.Position;
                reader.Reset();
                var hash = Texture2DExtensions.GetImageHash(new Texture2D(reader));
                reader.Position = pos;
                return hash;
            } else
            {
                return XXH64.DigestOf(GetRawData()).ToString("x");
            }
        }

        /// <summary>
        /// XXH64 over the resource slices this object's StreamingInfo fields
        /// name, or null when it names none. A StreamingInfo is serialized as
        /// offset (UInt64 from 2020, UInt32 before), size (UInt32) and an
        /// aligned "archive:/" path string, so every such string in the raw
        /// bytes is read back with the two fields before it. A candidate whose
        /// fields do not describe a range inside the named resource fails.
        /// </summary>
        public string GetStreamHash()
        {
            var raw = GetRawData();
            var marker = System.Text.Encoding.ASCII.GetBytes("archive:/");
            var wide = version[0] >= 2020;
            var headerSize = (wide ? 8 : 4) + 4 + 4;
            XXH64 digest = null;
            var span = raw.AsSpan();
            for (var start = 0; start < raw.Length;)
            {
                var index = span[start..].IndexOf(marker);
                if (index < 0)
                {
                    break;
                }
                index += start;
                start = index + marker.Length;
                if (index < headerSize)
                {
                    continue;
                }
                var length = BitConverter.ToInt32(raw, index - 4);
                if (length < marker.Length || index + length > raw.Length)
                {
                    continue;
                }
                var path = System.Text.Encoding.UTF8.GetString(raw, index, length);
                long offset = wide ? (long)BitConverter.ToUInt64(raw, index - 16) : BitConverter.ToUInt32(raw, index - 12);
                long size = BitConverter.ToUInt32(raw, index - 8);
                if (size == 0)
                {
                    continue;
                }
                byte[] data;
                try
                {
                    data = new ResourceReader(path, assetsFile, offset, size).GetData();
                }
                catch (Exception)
                {
                    // Not provably a stream reference: no reuse key.
                    return "unreadable";
                }
                digest ??= new XXH64();
                digest.Update(BitConverter.GetBytes(data.LongLength));
                digest.Update(data);
                start = index + length;
            }
            return digest?.Digest().ToString("x");
        }

        public string Dump()
        {
            if (serializedType?.m_Type != null)
            {
                return TypeTreeHelper.ReadTypeString(serializedType.m_Type, reader);
            }
            return null;
        }

        public string Dump(TypeTree m_Type)
        {
            if (m_Type != null)
            {
                return TypeTreeHelper.ReadTypeString(m_Type, reader);
            }
            return null;
        }

        public OrderedDictionary ToType()
        {
            if (serializedType?.m_Type != null)
            {
                return TypeTreeHelper.ReadType(serializedType.m_Type, reader);
            }
            return null;
        }

        public OrderedDictionary ToType(TypeTree m_Type)
        {
            if (m_Type != null)
            {
                return TypeTreeHelper.ReadType(m_Type, reader);
            }
            return null;
        }

        public OrderedDictionary ToTypePartial(TypeTree m_Type, out Exception readException, out long bytesRead)
        {
            if (m_Type != null)
            {
                return TypeTreeHelper.ReadTypePartial(m_Type, reader, out readException, out bytesRead);
            }
            readException = null;
            bytesRead = 0;
            return null;
        }

        public bool TryReadTypePrefixBeforeField(
            TypeTree m_Type,
            string fieldName,
            string fieldType,
            out OrderedDictionary prefix,
            out long bytesRead,
            out Exception readException)
        {
            if (m_Type != null)
            {
                return TypeTreeHelper.TryReadTopLevelPrefixBeforeField(
                    m_Type,
                    reader,
                    fieldName,
                    fieldType,
                    out prefix,
                    out bytesRead,
                    out readException);
            }
            prefix = null;
            bytesRead = 0;
            readException = null;
            return false;
        }

        public byte[] GetRawData()
        {
            Logger.Verbose($"Dumping raw bytes of the object with {m_PathID} in file {assetsFile.fileName}...");
            long pos = reader.Position;
            reader.Reset();
            byte[] data = reader.ReadBytes((int)byteSize);
            reader.Position = pos;
            return data;
        }
    }
}
