using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace LazyMonsters.BundleReading
{
    /// <summary>Something bytes can be read from at any offset: a bundle's unpacked data, or a plain file.</summary>
    public interface IDataSource
    {
        long Length { get; }
        /// <summary>Reads exactly <paramref name="count"/> bytes or throws.</summary>
        void Read(long offset, byte[] buffer, int bufferOffset, int count);
    }

    public enum BundleCompression
    {
        None = 0,
        Lzma = 1,
        Lz4 = 2,
        Lz4Hc = 3,
    }

    public sealed class BundleBlock
    {
        public uint UncompressedSize;
        public uint CompressedSize;
        public ushort Flags;
        /// <summary>Offset of the packed block in the file (absolute, the bundle's own offset included).</summary>
        public long FileOffset;
        /// <summary>Offset of the unpacked block in the bundle's data.</summary>
        public long DataOffset;
        public BundleCompression Compression { get { return (BundleCompression)(Flags & 0x3F); } }
    }

    /// <summary>One file inside the bundle (the asset file, its .resS, its .resource).</summary>
    public sealed class BundleNode
    {
        public long Offset;
        public long Size;
        public uint Flags;
        public string Path;
        /// <summary>Bit 2 marks a serialized asset file.</summary>
        public bool IsSerializedFile { get { return (Flags & 4) != 0; } }
    }

    public sealed class BundleOptions
    {
        /// <summary>
        /// Where a large LZMA block is unpacked to (a temporary file, deleted on close). Null: always unpack into memory.
        /// </summary>
        public string SpillDirectory;
        /// <summary>LZMA blocks at least this large go to the spill directory when one is given.</summary>
        public long SpillThreshold = 32L * 1024 * 1024;
        /// <summary>How many unpacked LZ4 blocks are kept (a block is usually 128 KB).</summary>
        public int Lz4CacheBlocks = 16;
    }

    /// <summary>
    /// Reader for a Unity AssetBundle in the UnityFS format (versions 6 to 8). Gives random access to the bundle's
    /// unpacked data; with LZ4 blocks only the blocks touched are unpacked, an LZMA block is unpacked whole on first touch.
    /// Not thread safe: use one instance from one thread at a time.
    /// </summary>
    public sealed class BundleFile : IDataSource, IDisposable
    {
        private const int FlagCompressionMask = 0x3F;
        private const int FlagBlocksInfoAtEnd = 0x80;
        private const int FlagPaddingAtStart = 0x200;

        private FileStream _fs;
        private readonly BundleOptions _options;
        private long[] _blockStarts;
        private long _length;

        // unpacked LZ4 blocks, oldest first
        private readonly Dictionary<int, byte[]> _cache = new Dictionary<int, byte[]>();
        private readonly Queue<int> _cacheOrder = new Queue<int>();
        private byte[] _packed = new byte[0];

        // unpacked LZMA blocks
        private Dictionary<int, byte[]> _lzmaMemory;
        private Dictionary<int, FileStream> _lzmaSpill;

        public string FilePath { get; private set; }
        /// <summary>Where the bundle starts in the file (not 0 when a bundle is embedded in a DLL).</summary>
        public long BundleOffset { get; private set; }
        public uint FormatVersion { get; private set; }
        public string PlayerVersion { get; private set; }
        public string EngineVersion { get; private set; }
        public long BundleSize { get; private set; }
        public uint Flags { get; private set; }
        public BundleBlock[] Blocks { get; private set; }
        public BundleNode[] Nodes { get; private set; }

        /// <summary>Unpacked size of all blocks.</summary>
        public long Length { get { return _length; } }

        // counters, for the test program and the log
        public int BlocksUnpacked { get; private set; }
        public long PackedBytesRead { get; private set; }
        public long BytesUnpacked { get; private set; }

        /// <summary>The compression of the data blocks: the first block that has one, else None.</summary>
        public BundleCompression DataCompression
        {
            get
            {
                foreach (var b in Blocks) if (b.Compression != BundleCompression.None) return b.Compression;
                return BundleCompression.None;
            }
        }

        private BundleFile(BundleOptions options)
        {
            _options = options ?? new BundleOptions();
        }

        public static BundleFile Open(string path, long bundleOffset = 0, BundleOptions options = null)
        {
            var b = new BundleFile(options);
            try
            {
                b.FilePath = path;
                b.BundleOffset = bundleOffset;
                b._fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
                b.ReadHeader();
                return b;
            }
            catch
            {
                b.Dispose();
                throw;
            }
        }

        /// <summary>True when the file has the UnityFS signature at the offset.</summary>
        public static bool IsBundle(string path, long offset = 0)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length < offset + 8) return false;
                fs.Position = offset;
                var sig = new byte[8];
                if (fs.Read(sig, 0, 8) != 8) return false;
                return sig[0] == 'U' && sig[1] == 'n' && sig[2] == 'i' && sig[3] == 't' && sig[4] == 'y' && sig[5] == 'F' && sig[6] == 'S' && sig[7] == 0;
            }
        }

        /// <summary>Finds bundles embedded in another file (a DLL's resources): every offset where "UnityFS\0" is followed by a plausible header.</summary>
        public static List<long> FindEmbedded(string path)
        {
            var found = new List<long>();
            byte[] sig = { (byte)'U', (byte)'n', (byte)'i', (byte)'t', (byte)'y', (byte)'F', (byte)'S', 0, 0, 0, 0 };
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.SequentialScan))
            {
                var buf = new byte[1 << 16];
                long basePos = 0;
                int keep = 0;
                while (true)
                {
                    int got = fs.Read(buf, keep, buf.Length - keep);
                    if (got <= 0) break;
                    int len = keep + got;
                    for (int i = 0; i + 12 <= len; i++)
                    {
                        if (buf[i] != (byte)'U') continue;
                        bool ok = true;
                        for (int k = 1; k < sig.Length; k++) if (buf[i + k] != sig[k]) { ok = false; break; }
                        if (ok && buf[i + 11] >= 6 && buf[i + 11] <= 8) found.Add(basePos + i);
                    }
                    keep = Math.Min(11, len);
                    Buffer.BlockCopy(buf, len - keep, buf, 0, keep);
                    basePos += len - keep;
                }
            }
            return found;
        }

        private void ReadHeader()
        {
            long fileLen = _fs.Length;
            int headLen = (int)Math.Min(1024, fileLen - BundleOffset);
            if (headLen < 48) throw new InvalidDataException("not a Unity bundle: too short");
            var head = new byte[headLen];
            ReadFile(BundleOffset, head, 0, headLen);
            var r = new ByteReader(head, true);
            string sig = r.ReadCString();
            if (sig != "UnityFS") throw new InvalidDataException("not a UnityFS bundle (signature '" + sig + "')");
            FormatVersion = r.ReadUInt32();
            if (FormatVersion < 6 || FormatVersion > 8) throw new NotSupportedException("UnityFS version " + FormatVersion + " is not handled");
            PlayerVersion = r.ReadCString();
            EngineVersion = r.ReadCString();
            BundleSize = r.ReadInt64();
            uint packedInfoSize = r.ReadUInt32();
            uint infoSize = r.ReadUInt32();
            Flags = r.ReadUInt32();
            if (FormatVersion >= 7) r.Align(16);
            if (packedInfoSize > 256u * 1024 * 1024 || infoSize > 256u * 1024 * 1024) throw new InvalidDataException("bundle directory too large");

            long infoPos;
            long dataPos;
            if ((Flags & FlagBlocksInfoAtEnd) != 0)
            {
                long end = BundleSize > 0 ? BundleSize : fileLen - BundleOffset;
                infoPos = BundleOffset + end - packedInfoSize;
                dataPos = BundleOffset + r.Position;
            }
            else
            {
                infoPos = BundleOffset + r.Position;
                dataPos = infoPos + packedInfoSize;
            }
            if ((Flags & FlagPaddingAtStart) != 0)
            {
                long rel = dataPos - BundleOffset;
                dataPos = BundleOffset + ((rel + 15) & ~15L);
            }

            var packedInfo = new byte[packedInfoSize];
            ReadFile(infoPos, packedInfo, 0, (int)packedInfoSize);
            byte[] info;
            switch ((BundleCompression)(Flags & FlagCompressionMask))
            {
                case BundleCompression.None:
                    info = packedInfo;
                    break;
                case BundleCompression.Lzma:
                    info = new byte[infoSize];
                    LzmaDecoder.Decode(new MemoryStream(packedInfo, false), packedInfo.Length, info, (int)infoSize);
                    break;
                case BundleCompression.Lz4:
                case BundleCompression.Lz4Hc:
                    info = new byte[infoSize];
                    if (Lz4.Decode(packedInfo, 0, packedInfo.Length, info, 0, info.Length) != infoSize)
                        throw new InvalidDataException("bundle directory: wrong unpacked size");
                    break;
                default:
                    throw new NotSupportedException("bundle directory compression " + (Flags & FlagCompressionMask) + " is not handled");
            }

            var ir = new ByteReader(info, true);
            ir.Skip(16); // hash of the unpacked data
            int blockCount = ir.ReadInt32();
            if (blockCount < 0 || blockCount > info.Length / 10) throw new InvalidDataException("bundle directory: bad block count");
            Blocks = new BundleBlock[blockCount];
            _blockStarts = new long[blockCount];
            long filePos = dataPos, outPos = 0;
            for (int i = 0; i < blockCount; i++)
            {
                var b = new BundleBlock();
                b.UncompressedSize = ir.ReadUInt32();
                b.CompressedSize = ir.ReadUInt32();
                b.Flags = ir.ReadUInt16();
                b.FileOffset = filePos;
                b.DataOffset = outPos;
                filePos += b.CompressedSize;
                outPos += b.UncompressedSize;
                Blocks[i] = b;
                _blockStarts[i] = b.DataOffset;
            }
            _length = outPos;
            if (filePos > fileLen) throw new InvalidDataException("bundle is cut short: its blocks end past the end of the file");

            int nodeCount = ir.ReadInt32();
            if (nodeCount < 0 || nodeCount > info.Length / 21) throw new InvalidDataException("bundle directory: bad file count");
            Nodes = new BundleNode[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                var n = new BundleNode();
                n.Offset = ir.ReadInt64();
                n.Size = ir.ReadInt64();
                n.Flags = ir.ReadUInt32();
                n.Path = ir.ReadCString();
                if (n.Offset < 0 || n.Size < 0 || n.Offset + n.Size > _length) throw new InvalidDataException("bundle directory: file '" + n.Path + "' lies outside the data");
                Nodes[i] = n;
            }
        }

        /// <summary>Finds a file in the bundle by the last part of a path such as "archive:/CAB-x/CAB-x.resS".</summary>
        public BundleNode FindNode(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            int slash = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            string name = slash >= 0 ? path.Substring(slash + 1) : path;
            foreach (var n in Nodes)
                if (string.Equals(n.Path, name, StringComparison.OrdinalIgnoreCase)) return n;
            return null;
        }

        public void Read(long offset, byte[] buffer, int bufferOffset, int count)
        {
            if (_fs == null) throw new ObjectDisposedException("BundleFile");
            if (offset < 0 || count < 0 || offset + count > _length) throw new ArgumentOutOfRangeException("offset", "read outside the bundle's data");
            if (count == 0) return;
            int bi = Array.BinarySearch(_blockStarts, offset);
            if (bi < 0) bi = ~bi - 1;
            while (count > 0)
            {
                // zero-length blocks can share a start offset: move on to the one that holds the byte
                while (Blocks[bi].UncompressedSize == 0 || offset >= Blocks[bi].DataOffset + Blocks[bi].UncompressedSize) bi++;
                var b = Blocks[bi];
                int inBlock = (int)(offset - b.DataOffset);
                int n = (int)Math.Min(count, b.UncompressedSize - inBlock);
                switch (b.Compression)
                {
                    case BundleCompression.None:
                        ReadFile(b.FileOffset + inBlock, buffer, bufferOffset, n);
                        break;
                    case BundleCompression.Lz4:
                    case BundleCompression.Lz4Hc:
                        if (inBlock == 0 && n == b.UncompressedSize && !_cache.ContainsKey(bi))
                        {
                            // the whole block is wanted: unpack straight into the caller's buffer
                            LoadPacked(b);
                            if (Lz4.Decode(_packed, 0, (int)b.CompressedSize, buffer, bufferOffset, n) != n)
                                throw new InvalidDataException("LZ4 block " + bi + ": wrong unpacked size");
                            Count(b);
                        }
                        else
                        {
                            Buffer.BlockCopy(GetLz4Block(bi), inBlock, buffer, bufferOffset, n);
                        }
                        break;
                    case BundleCompression.Lzma:
                        ReadLzma(bi, inBlock, buffer, bufferOffset, n);
                        break;
                    default:
                        throw new NotSupportedException("block compression " + (int)b.Compression + " is not handled");
                }
                offset += n;
                bufferOffset += n;
                count -= n;
            }
        }

        public byte[] Read(long offset, int count)
        {
            var buf = new byte[count];
            Read(offset, buf, 0, count);
            return buf;
        }

        private void Count(BundleBlock b)
        {
            BlocksUnpacked++;
            PackedBytesRead += b.CompressedSize;
            BytesUnpacked += b.UncompressedSize;
        }

        private void LoadPacked(BundleBlock b)
        {
            if (_packed.Length < b.CompressedSize) _packed = new byte[Math.Max((int)b.CompressedSize, 160 * 1024)];
            ReadFile(b.FileOffset, _packed, 0, (int)b.CompressedSize);
        }

        private byte[] GetLz4Block(int bi)
        {
            byte[] data;
            if (_cache.TryGetValue(bi, out data)) return data;
            var b = Blocks[bi];
            int size = (int)b.UncompressedSize;
            data = null;
            if (_cacheOrder.Count >= Math.Max(1, _options.Lz4CacheBlocks))
            {
                int old = _cacheOrder.Dequeue();
                byte[] reuse = _cache[old];
                _cache.Remove(old);
                if (reuse.Length >= size) data = reuse; // reuse the buffer: no garbage per block
            }
            if (data == null) data = new byte[Math.Max(size, 128 * 1024)];
            LoadPacked(b);
            if (Lz4.Decode(_packed, 0, (int)b.CompressedSize, data, 0, size) != size)
                throw new InvalidDataException("LZ4 block " + bi + ": wrong unpacked size");
            Count(b);
            _cache[bi] = data;
            _cacheOrder.Enqueue(bi);
            return data;
        }

        private void ReadLzma(int bi, int inBlock, byte[] buffer, int bufferOffset, int n)
        {
            byte[] mem;
            FileStream spill;
            if (_lzmaMemory != null && _lzmaMemory.TryGetValue(bi, out mem))
            {
                Buffer.BlockCopy(mem, inBlock, buffer, bufferOffset, n);
                return;
            }
            if (_lzmaSpill != null && _lzmaSpill.TryGetValue(bi, out spill))
            {
                spill.Position = inBlock;
                ReadFully(spill, buffer, bufferOffset, n);
                return;
            }

            var b = Blocks[bi];
            _fs.Position = b.FileOffset;
            if (_options.SpillDirectory != null && b.UncompressedSize >= _options.SpillThreshold)
            {
                Directory.CreateDirectory(_options.SpillDirectory);
                string tmp = Path.Combine(_options.SpillDirectory, "lzma-" + Guid.NewGuid().ToString("N") + ".tmp");
                spill = new FileStream(tmp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.DeleteOnClose);
                try
                {
                    LzmaDecoder.Decode(_fs, b.CompressedSize, spill, b.UncompressedSize);
                    spill.Flush();
                }
                catch
                {
                    spill.Dispose();
                    throw;
                }
                if (_lzmaSpill == null) _lzmaSpill = new Dictionary<int, FileStream>();
                _lzmaSpill[bi] = spill;
            }
            else
            {
                if (b.UncompressedSize > 0x7FFFFFC7u) throw new NotSupportedException("LZMA block over 2 GB needs a spill directory");
                mem = new byte[b.UncompressedSize];
                LzmaDecoder.Decode(_fs, b.CompressedSize, mem, (int)b.UncompressedSize);
                if (_lzmaMemory == null) _lzmaMemory = new Dictionary<int, byte[]>();
                _lzmaMemory[bi] = mem;
            }
            Count(b);
            ReadLzma(bi, inBlock, buffer, bufferOffset, n);
        }

        private void ReadFile(long position, byte[] buffer, int offset, int count)
        {
            _fs.Position = position;
            ReadFully(_fs, buffer, offset, count);
        }

        private static void ReadFully(Stream s, byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int got = s.Read(buffer, offset, count);
                if (got <= 0) throw new EndOfStreamException("file ended early");
                offset += got;
                count -= got;
            }
        }

        /// <summary>Drops unpacked data (LZ4 cache, LZMA blocks and their temporary files) but keeps the file open.</summary>
        public void ReleaseUnpacked()
        {
            _cache.Clear();
            _cacheOrder.Clear();
            _lzmaMemory = null;
            if (_lzmaSpill != null)
            {
                foreach (var s in _lzmaSpill.Values) s.Dispose();
                _lzmaSpill = null;
            }
        }

        public void Dispose()
        {
            ReleaseUnpacked();
            if (_fs != null)
            {
                _fs.Dispose();
                _fs = null;
            }
        }
    }

    /// <summary>A plain file as a data source (loose .assets and .resS files).</summary>
    public sealed class FileDataSource : IDataSource, IDisposable
    {
        private FileStream _fs;

        public FileDataSource(string path)
        {
            _fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        }

        public long Length { get { return _fs.Length; } }

        public void Read(long offset, byte[] buffer, int bufferOffset, int count)
        {
            _fs.Position = offset;
            while (count > 0)
            {
                int got = _fs.Read(buffer, bufferOffset, count);
                if (got <= 0) throw new EndOfStreamException("file ended early");
                bufferOffset += got;
                count -= got;
            }
        }

        public void Dispose()
        {
            if (_fs != null) { _fs.Dispose(); _fs = null; }
        }
    }

    /// <summary>Reads numbers and strings from a byte array, big or little endian.</summary>
    internal sealed class ByteReader
    {
        private readonly byte[] _d;
        public int Position;
        public bool BigEndian;

        public ByteReader(byte[] data, bool bigEndian)
        {
            _d = data;
            BigEndian = bigEndian;
        }

        public int Length { get { return _d.Length; } }

        private void Need(int n)
        {
            if (n < 0 || Position + n > _d.Length) throw new EndOfStreamException("data ended early");
        }

        public byte ReadByte() { Need(1); return _d[Position++]; }

        public ushort ReadUInt16()
        {
            Need(2);
            int a = _d[Position], b = _d[Position + 1];
            Position += 2;
            return (ushort)(BigEndian ? (a << 8) | b : (b << 8) | a);
        }

        public short ReadInt16() { return (short)ReadUInt16(); }

        public uint ReadUInt32()
        {
            Need(4);
            uint a = _d[Position], b = _d[Position + 1], c = _d[Position + 2], e = _d[Position + 3];
            Position += 4;
            return BigEndian ? (a << 24) | (b << 16) | (c << 8) | e : (e << 24) | (c << 16) | (b << 8) | a;
        }

        public int ReadInt32() { return (int)ReadUInt32(); }

        public long ReadInt64()
        {
            ulong x = ReadUInt32(), y = ReadUInt32();
            return (long)(BigEndian ? (x << 32) | y : (y << 32) | x);
        }

        public string ReadCString()
        {
            int start = Position;
            while (true)
            {
                Need(1);
                if (_d[Position++] == 0) break;
            }
            return Encoding.UTF8.GetString(_d, start, Position - 1 - start);
        }

        public void Skip(int n) { Need(n); Position += n; }

        public void Align(int n) { int p = (Position + n - 1) / n * n; Need(p - Position); Position = p; }
    }
}
