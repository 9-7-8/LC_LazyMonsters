using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LazyMonsters.BundleReading
{
    public sealed class TypeTreeNode
    {
        public int Level;
        public bool IsArray;
        public int ByteSize;
        public int MetaFlag;
        public string Type;
        public string Name;
        /// <summary>Index one past this node's last descendant.</summary>
        public int End;
        public bool AlignAfter { get { return (MetaFlag & 0x4000) != 0; } }
    }

    public sealed class SerializedType
    {
        public int ClassId;
        /// <summary>Null when the file carries no type information.</summary>
        public TypeTreeNode[] Tree;
    }

    public sealed class ObjectInfo
    {
        public long PathId;
        /// <summary>Offset from the start of the serialized file.</summary>
        public long ByteStart;
        public uint ByteSize;
        public int TypeIndex;
        public int ClassId;
    }

    /// <summary>
    /// The header, type list and object table of a Unity serialized asset file (format versions 17 to 22;
    /// Unity 2022.3 writes 22). Object contents are not read here.
    /// </summary>
    public sealed class SerializedFile
    {
        public const int ClassIdTexture2D = 28;

        public uint FormatVersion;
        public long FileSize;
        public long DataOffset;
        public bool BigEndian;
        public string UnityVersion;
        public int TargetPlatform;
        public bool HasTypeTrees;
        public SerializedType[] Types;
        public ObjectInfo[] Objects;

        /// <summary>Reads the file that starts at <paramref name="baseOffset"/> of the source.</summary>
        public static SerializedFile Read(IDataSource source, long baseOffset, long length)
        {
            if (length < 20) throw new InvalidDataException("serialized file too short");
            var f = new SerializedFile();
            var head = new byte[(int)Math.Min(48, length)];
            source.Read(baseOffset, head, 0, head.Length);
            var hr = new ByteReader(head, true);
            uint metadataSize = hr.ReadUInt32();
            f.FileSize = hr.ReadUInt32();
            f.FormatVersion = hr.ReadUInt32();
            f.DataOffset = hr.ReadUInt32();
            f.BigEndian = hr.ReadByte() != 0;
            hr.Skip(3);
            if (f.FormatVersion < 17 || f.FormatVersion > 22)
                throw new NotSupportedException("serialized file version " + f.FormatVersion + " is not handled (17 to 22 are)");
            if (f.FormatVersion >= 22)
            {
                if (head.Length < 48) throw new InvalidDataException("serialized file too short");
                metadataSize = hr.ReadUInt32();
                f.FileSize = hr.ReadInt64();
                f.DataOffset = hr.ReadInt64();
                hr.Skip(8);
            }
            int headerSize = hr.Position;
            if (metadataSize > length - headerSize || metadataSize > int.MaxValue - 64)
                throw new InvalidDataException("serialized file: bad metadata size");
            if (f.DataOffset < 0 || f.DataOffset > length) throw new InvalidDataException("serialized file: bad data offset");

            var meta = new byte[metadataSize];
            source.Read(baseOffset + headerSize, meta, 0, meta.Length);
            var r = new ByteReader(meta, f.BigEndian);
            uint v = f.FormatVersion;

            f.UnityVersion = r.ReadCString();
            f.TargetPlatform = r.ReadInt32();
            f.HasTypeTrees = r.ReadByte() != 0;

            int typeCount = r.ReadInt32();
            if (typeCount < 0 || typeCount > meta.Length / 23) throw new InvalidDataException("serialized file: bad type count");
            f.Types = new SerializedType[typeCount];
            for (int i = 0; i < typeCount; i++)
            {
                var t = new SerializedType();
                t.ClassId = r.ReadInt32();
                r.Skip(1); // stripped
                r.Skip(2); // script type index
                if (t.ClassId == 114) r.Skip(16); // script id
                r.Skip(16); // type hash
                if (f.HasTypeTrees)
                {
                    int nodeCount = r.ReadInt32();
                    int stringSize = r.ReadInt32();
                    int nodeSize = v >= 19 ? 32 : 24;
                    if (nodeCount < 0 || stringSize < 0 || (long)nodeCount * nodeSize + stringSize > meta.Length - r.Position)
                        throw new InvalidDataException("serialized file: bad type tree");
                    if (t.ClassId == ClassIdTexture2D)
                        t.Tree = ReadTree(meta, r.Position, nodeCount, nodeSize, stringSize, f.BigEndian);
                    r.Skip(nodeCount * nodeSize + stringSize);
                    if (v >= 21)
                    {
                        int deps = r.ReadInt32();
                        if (deps < 0) throw new InvalidDataException("serialized file: bad type dependencies");
                        r.Skip(deps * 4);
                    }
                }
                f.Types[i] = t;
            }

            int objectCount = r.ReadInt32();
            if (objectCount < 0 || objectCount > meta.Length / 20) throw new InvalidDataException("serialized file: bad object count");
            f.Objects = new ObjectInfo[objectCount];
            for (int i = 0; i < objectCount; i++)
            {
                var o = new ObjectInfo();
                r.Align(4);
                o.PathId = r.ReadInt64();
                long start = v >= 22 ? r.ReadInt64() : r.ReadUInt32();
                o.ByteStart = start + f.DataOffset;
                o.ByteSize = r.ReadUInt32();
                o.TypeIndex = r.ReadInt32();
                if (o.TypeIndex < 0 || o.TypeIndex >= typeCount) throw new InvalidDataException("serialized file: object with a bad type");
                o.ClassId = f.Types[o.TypeIndex].ClassId;
                if (start < 0 || o.ByteStart + o.ByteSize > length) throw new InvalidDataException("serialized file: object outside the file");
                f.Objects[i] = o;
            }
            // script types, externals, ref types and user information follow; not needed here
            return f;
        }

        private static TypeTreeNode[] ReadTree(byte[] meta, int pos, int nodeCount, int nodeSize, int stringSize, bool bigEndian)
        {
            var r = new ByteReader(meta, bigEndian);
            r.Position = pos;
            int stringsAt = pos + nodeCount * nodeSize;
            var nodes = new TypeTreeNode[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                r.Position = pos + i * nodeSize;
                var n = new TypeTreeNode();
                r.Skip(2); // version
                n.Level = r.ReadByte();
                n.IsArray = (r.ReadByte() & 1) != 0;
                uint typeOff = r.ReadUInt32();
                uint nameOff = r.ReadUInt32();
                n.ByteSize = r.ReadInt32();
                r.Skip(4); // index
                n.MetaFlag = r.ReadInt32();
                n.Type = TreeString(meta, stringsAt, stringSize, typeOff);
                n.Name = TreeString(meta, stringsAt, stringSize, nameOff);
                nodes[i] = n;
            }
            for (int i = 0; i < nodeCount; i++)
            {
                int e = i + 1;
                while (e < nodeCount && nodes[e].Level > nodes[i].Level) e++;
                nodes[i].End = e;
            }
            return nodes;
        }

        private static string TreeString(byte[] meta, int stringsAt, int stringSize, uint offset)
        {
            if ((offset & 0x80000000u) != 0)
            {
                // Offsets into Unity's built-in string table. Only the few a Texture2D needs are known here;
                // every other Texture2D field name is stored in the file's own string buffer.
                switch (offset & 0x7FFFFFFFu)
                {
                    case 49: return "Array";
                    case 55: return "Base";
                    case 76: return "bool";
                    case 81: return "char";
                    case 106: return "data";
                    case 222: return "int";
                    case 427: return "m_Name";
                    case 795: return "size";
                    case 840: return "string";
                    case 894: return "TypelessData";
                    case 921: return "UInt64";
                    case 928: return "UInt8";
                    case 934: return "unsigned int";
                    case 981: return "vector";
                    default: return "#" + (offset & 0x7FFFFFFFu);
                }
            }
            if (offset >= (uint)stringSize) return "?";
            int start = stringsAt + (int)offset, end = start, limit = stringsAt + stringSize;
            while (end < limit && meta[end] != 0) end++;
            return Encoding.UTF8.GetString(meta, start, end - start);
        }
    }

    /// <summary>Reads forward through one object with a small buffer; skipping costs nothing.</summary>
    internal sealed class ObjectCursor
    {
        private readonly IDataSource _src;
        private readonly long _start, _end;
        private readonly bool _big;
        private readonly byte[] _buf = new byte[512];
        private long _bufAt = -1;
        private int _bufLen;
        public long Position; // absolute in the source

        public ObjectCursor(IDataSource src, long start, long size, bool bigEndian)
        {
            _src = src;
            _start = start;
            _end = start + size;
            _big = bigEndian;
            Position = start;
        }

        public long Relative { get { return Position - _start; } }
        public long Remaining { get { return _end - Position; } }

        private int Byte()
        {
            if (Position >= _end) throw new EndOfStreamException("object ended early");
            if (_bufAt < 0 || Position < _bufAt || Position >= _bufAt + _bufLen)
            {
                _bufAt = Position;
                _bufLen = (int)Math.Min(_buf.Length, _end - Position);
                _src.Read(_bufAt, _buf, 0, _bufLen);
            }
            return _buf[(int)(Position++ - _bufAt)];
        }

        public bool ReadBool() { return Byte() != 0; }

        public uint ReadUInt32()
        {
            uint a = (uint)Byte(), b = (uint)Byte(), c = (uint)Byte(), d = (uint)Byte();
            return _big ? (a << 24) | (b << 16) | (c << 8) | d : (d << 24) | (c << 16) | (b << 8) | a;
        }

        public int ReadInt32() { return (int)ReadUInt32(); }

        public ulong ReadUInt64()
        {
            ulong x = ReadUInt32(), y = ReadUInt32();
            return _big ? (x << 32) | y : (y << 32) | x;
        }

        public byte[] ReadBytes(int n)
        {
            var bytes = new byte[n];
            for (int i = 0; i < n; i++) bytes[i] = (byte)Byte();
            return bytes;
        }

        public void Skip(long n)
        {
            if (n < 0 || Position + n > _end) throw new EndOfStreamException("object ended early");
            Position += n;
        }

        public void Align()
        {
            long rel = (Relative + 3) & ~3L;
            Position = Math.Min(_start + rel, _end);
        }

        public string ReadAlignedString()
        {
            int n = ReadInt32();
            if (n < 0 || n > Remaining) throw new InvalidDataException("bad string length");
            byte[] bytes = ReadBytes(n);
            Align();
            return Encoding.UTF8.GetString(bytes);
        }
    }

    /// <summary>Reads the Texture2D record: through the file's type tree when it has one, else the fixed Unity 2022.3 layout.</summary>
    public static class Texture2DReader
    {
        /// <summary>
        /// Fills name, size, format and data location. Offsets are relative to the source the file was read from
        /// (<see cref="TextureEntry.DataOffset"/> for inline data; the stream fields as written in the file).
        /// </summary>
        public static TextureEntry Read(IDataSource source, long fileBase, SerializedFile file, ObjectInfo obj, bool forceFixedLayout = false)
        {
            var c = new ObjectCursor(source, fileBase + obj.ByteStart, obj.ByteSize, file.BigEndian);
            var e = new TextureEntry();
            e.PathId = obj.PathId;
            e.ImageCount = 1;
            var tree = file.Types[obj.TypeIndex].Tree;
            if (tree != null && tree.Length > 0 && !forceFixedLayout)
            {
                ReadWithTree(c, tree, e);
                e.UsedTypeTree = true;
            }
            else
            {
                // Without type information only the layout this was written for can be trusted.
                if (!forceFixedLayout && (file.UnityVersion == null || !file.UnityVersion.StartsWith("2022.3.", StringComparison.Ordinal)))
                    throw new NotSupportedException("no type tree, and Unity " + file.UnityVersion + " is not 2022.3");
                ReadFixed(c, e);
            }
            if (c.Remaining != 0)
                throw new InvalidDataException("Texture2D record: " + c.Remaining + " bytes left over (layout not as expected)");
            if (e.Width < 0 || e.Height < 0 || e.Width > 65536 || e.Height > 65536 || e.MipCount < 0 || e.MipCount > 32)
                throw new InvalidDataException("Texture2D record: implausible size " + e.Width + "x" + e.Height + " mips " + e.MipCount);
            e.IsInline = e.InlineSize > 0;
            if (e.IsInline)
            {
                e.DataOffset = e.InlineOffset;
                e.DataSize = e.InlineSize;
            }
            else
            {
                e.DataOffset = -1; // resolved by the index builder
                e.DataSize = e.StreamSize;
            }
            return e;
        }

        // The layout written by Unity 2022.3 (checked against the type trees of 2022.3.9f1 and 2022.3.62f2 bundles).
        private static void ReadFixed(ObjectCursor c, TextureEntry e)
        {
            e.Name = c.ReadAlignedString();
            c.Skip(4);              // m_ForcedFallbackFormat
            c.Skip(2); c.Align();   // m_DownscaleFallback, m_IsAlphaChannelOptional
            e.Width = c.ReadInt32();
            e.Height = c.ReadInt32();
            e.CompleteImageSize = c.ReadUInt32();
            e.MipsStripped = c.ReadInt32();
            e.Format = c.ReadInt32();
            e.MipCount = c.ReadInt32();
            e.IsReadable = c.ReadBool();
            c.Skip(2); c.Align();   // m_IsPreProcessed, m_IgnoreMipmapLimit
            c.ReadAlignedString();  // m_MipmapLimitGroupName
            e.StreamingMipmaps = c.ReadBool(); c.Align();
            c.Skip(4);              // m_StreamingMipmapsPriority
            e.ImageCount = c.ReadInt32();
            e.Dimension = c.ReadInt32();
            c.Skip(24);             // m_TextureSettings
            c.Skip(4);              // m_LightmapFormat
            e.ColorSpace = c.ReadInt32();
            int blob = c.ReadInt32(); // m_PlatformBlob
            if (blob < 0) throw new InvalidDataException("Texture2D record: bad platform blob");
            c.Skip(blob); c.Align();
            ReadImageData(c, e);
            e.StreamOffset = (long)c.ReadUInt64();
            e.StreamSize = c.ReadUInt32();
            e.StreamPath = c.ReadAlignedString();
        }

        private static void ReadImageData(ObjectCursor c, TextureEntry e)
        {
            int n = c.ReadInt32();
            if (n < 0 || n > c.Remaining) throw new InvalidDataException("Texture2D record: bad image data size");
            e.InlineSize = n;
            e.InlineOffset = c.Position;
            c.Skip(n);
            c.Align();
        }

        private static void ReadWithTree(ObjectCursor c, TypeTreeNode[] t, TextureEntry e)
        {
            int i = 1;
            while (i < t.Length)
            {
                var n = t[i];
                switch (n.Name)
                {
                    case "m_Name": e.Name = ReadString(c, t, i); break;
                    case "m_Width": e.Width = ReadInt(c, n); break;
                    case "m_Height": e.Height = ReadInt(c, n); break;
                    case "m_CompleteImageSize": e.CompleteImageSize = (uint)ReadInt(c, n); break;
                    case "m_MipsStripped": e.MipsStripped = ReadInt(c, n); break;
                    case "m_TextureFormat": e.Format = ReadInt(c, n); break;
                    case "m_MipCount": e.MipCount = ReadInt(c, n); break;
                    case "m_IsReadable": e.IsReadable = ReadBool(c, n); break;
                    case "m_StreamingMipmaps": e.StreamingMipmaps = ReadBool(c, n); break;
                    case "m_ImageCount": e.ImageCount = ReadInt(c, n); break;
                    case "m_TextureDimension": e.Dimension = ReadInt(c, n); break;
                    case "m_ColorSpace": e.ColorSpace = ReadInt(c, n); break;
                    case "image data":
                        if (!n.IsArray) throw new InvalidDataException("Texture2D type tree: image data is not an array");
                        ReadImageData(c, e);
                        break;
                    case "m_StreamData":
                        for (int k = i + 1; k < n.End; k = t[k].End)
                        {
                            var s = t[k];
                            if (s.Name == "offset") { e.StreamOffset = s.ByteSize == 8 ? (long)c.ReadUInt64() : c.ReadUInt32(); if (s.AlignAfter) c.Align(); }
                            else if (s.Name == "size") { e.StreamSize = c.ReadUInt32(); if (s.AlignAfter) c.Align(); }
                            else if (s.Name == "path") e.StreamPath = ReadString(c, t, k);
                            else Skip(c, t, k);
                        }
                        if (n.AlignAfter) c.Align();
                        break;
                    default: Skip(c, t, i); break;
                }
                i = n.End;
            }
        }

        private static int ReadInt(ObjectCursor c, TypeTreeNode n)
        {
            if (n.ByteSize != 4) throw new InvalidDataException("Texture2D type tree: " + n.Name + " is not 4 bytes");
            int v = c.ReadInt32();
            if (n.AlignAfter) c.Align();
            return v;
        }

        private static bool ReadBool(ObjectCursor c, TypeTreeNode n)
        {
            if (n.ByteSize != 1) throw new InvalidDataException("Texture2D type tree: " + n.Name + " is not 1 byte");
            bool v = c.ReadBool();
            if (n.AlignAfter) c.Align();
            return v;
        }

        // string: a node with one Array child of chars; alignment as flagged on either node
        private static string ReadString(ObjectCursor c, TypeTreeNode[] t, int i)
        {
            int n = c.ReadInt32();
            if (n < 0 || n > c.Remaining) throw new InvalidDataException("bad string length");
            byte[] sb = c.ReadBytes(n);
            bool align = t[i].AlignAfter || (i + 1 < t.Length && t[i + 1].Level > t[i].Level && t[i + 1].AlignAfter);
            if (align) c.Align();
            return Encoding.UTF8.GetString(sb);
        }

        /// <summary>Moves past any node using only sizes, array flags and alignment flags.</summary>
        private static void Skip(ObjectCursor c, TypeTreeNode[] t, int i)
        {
            var n = t[i];
            if (n.IsArray)
            {
                // children: the count, then the element type
                int count = c.ReadInt32();
                if (count < 0) throw new InvalidDataException("bad array length");
                int elem = t[i + 1].End;
                if (elem >= n.End) throw new InvalidDataException("array without an element type");
                var en = t[elem];
                if (en.End == elem + 1 && en.ByteSize > 0 && !en.AlignAfter) c.Skip((long)count * en.ByteSize);
                else for (int k = 0; k < count; k++) Skip(c, t, elem);
            }
            else if (n.End == i + 1)
            {
                if (n.ByteSize < 0) throw new InvalidDataException("leaf without a size: " + n.Name);
                c.Skip(n.ByteSize);
            }
            else
            {
                for (int k = i + 1; k < n.End; k = t[k].End) Skip(c, t, k);
            }
            if (n.AlignAfter) c.Align();
        }
    }
}
