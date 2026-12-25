using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace LazyMonsters.BundleReading
{
    /// <summary>One Texture2D found in a bundle: what is needed to recreate it and where its image bytes are.</summary>
    public sealed class TextureEntry
    {
        /// <summary>The serialized file inside the bundle that holds the object.</summary>
        public string CabPath;
        public long PathId;
        public string Name;
        public int Width;
        public int Height;
        /// <summary>UnityEngine.TextureFormat as a number.</summary>
        public int Format;
        public int MipCount;
        /// <summary>0 linear, 1 sRGB.</summary>
        public int ColorSpace;
        /// <summary>1 for a plain texture.</summary>
        public int ImageCount;
        /// <summary>UnityEngine.Rendering.TextureDimension; 2 for a plain 2D texture.</summary>
        public int Dimension;
        public uint CompleteImageSize;
        public int MipsStripped;
        public bool IsReadable;
        public bool StreamingMipmaps;

        /// <summary>True: the bytes are inside the object. False: they are in a stream file (.resS).</summary>
        public bool IsInline;
        /// <summary>The file the bytes are in: for a bundle the name of the file inside it, for loose files the file name.</summary>
        public string DataFile;
        /// <summary>Offset of the image bytes: in the bundle's unpacked data, or in <see cref="DataFile"/> for loose files. -1 when not found.</summary>
        public long DataOffset;
        /// <summary>Size of the image bytes, all mips of all images.</summary>
        public long DataSize;

        /// <summary>The stream reference as written in the object (empty for inline data).</summary>
        public string StreamPath;
        public long StreamOffset;
        public long StreamSize;

        // not saved in the cache file
        public long InlineOffset;
        public long InlineSize;
        public bool UsedTypeTree;

        public bool IsCrunched { get { return TextureFormats.IsCrunched(Format); } }
        public bool IsLinear { get { return ColorSpace == 0; } }
        public string FormatName { get { return TextureFormats.Name(Format); } }
        /// <summary>The size the format, dimensions and mip count predict, or -1 when not known (crunched and unusual formats).</summary>
        public long ExpectedSize { get { long one = TextureFormats.DataSize(Format, Width, Height, MipCount); return one < 0 ? -1 : one * Math.Max(1, ImageCount); } }
        /// <summary>True when the bytes can go straight into Texture2D.LoadRawTextureData.</summary>
        public bool IsLoadable { get { return DataOffset >= 0 && DataSize > 0 && !IsCrunched && Dimension == 2 && ImageCount == 1 && ExpectedSize == DataSize; } }
    }

    public static class TextureFormats
    {
        public static bool IsCrunched(int format)
        {
            return format == 28 || format == 29 || format == 64 || format == 65;
        }

        public static string Name(int f)
        {
            switch (f)
            {
                case 1: return "Alpha8";
                case 2: return "ARGB4444";
                case 3: return "RGB24";
                case 4: return "RGBA32";
                case 5: return "ARGB32";
                case 7: return "RGB565";
                case 8: return "BGR24(internal)";   // not in UnityEngine.TextureFormat: never treated as loadable
                case 9: return "R16";
                case 10: return "DXT1";
                case 11: return "DXT3(internal)";    // not in UnityEngine.TextureFormat: never treated as loadable
                case 12: return "DXT5";
                case 13: return "RGBA4444";
                case 14: return "BGRA32";
                case 15: return "RHalf";
                case 16: return "RGHalf";
                case 17: return "RGBAHalf";
                case 18: return "RFloat";
                case 19: return "RGFloat";
                case 20: return "RGBAFloat";
                case 21: return "YUY2";
                case 22: return "RGB9e5Float";
                case 24: return "BC6H";
                case 25: return "BC7";
                case 26: return "BC4";
                case 27: return "BC5";
                case 28: return "DXT1Crunched";
                case 29: return "DXT5Crunched";
                case 34: return "ETC_RGB4";
                case 45: return "ETC2_RGB";
                case 46: return "ETC2_RGBA1";
                case 47: return "ETC2_RGBA8";
                case 48: return "ASTC_4x4";
                case 49: return "ASTC_5x5";
                case 50: return "ASTC_6x6";
                case 51: return "ASTC_8x8";
                case 52: return "ASTC_10x10";
                case 53: return "ASTC_12x12";
                case 62: return "RG16";
                case 63: return "R8";
                case 64: return "ETC_RGB4Crunched";
                case 65: return "ETC2_RGBA8Crunched";
                case 72: return "RG32";
                case 73: return "RGB48";
                case 74: return "RGBA64";
                default: return "Format" + f.ToString(CultureInfo.InvariantCulture);
            }
        }

        /// <summary>Bytes of one image with all its mips, or -1 for formats not listed (crunched ones have no fixed size).</summary>
        public static long DataSize(int format, int width, int height, int mipCount)
        {
            int bytesPerPixel = 0, block = 0, blockBytes = 0;
            switch (format)
            {
                case 1: case 63: bytesPerPixel = 1; break;
                case 2: case 7: case 9: case 13: case 15: case 62: bytesPerPixel = 2; break;
                case 3: bytesPerPixel = 3; break;
                case 4: case 5: case 14: case 16: case 18: case 22: case 72: bytesPerPixel = 4; break;
                case 73: bytesPerPixel = 6; break;
                case 17: case 19: case 74: bytesPerPixel = 8; break;
                case 20: bytesPerPixel = 16; break;
                case 10: case 26: case 34: case 45: case 46: block = 4; blockBytes = 8; break;
                case 12: case 24: case 25: case 27: case 47: block = 4; blockBytes = 16; break;
                case 48: block = 4; blockBytes = 16; break;
                case 49: block = 5; blockBytes = 16; break;
                case 50: block = 6; blockBytes = 16; break;
                case 51: block = 8; blockBytes = 16; break;
                case 52: block = 10; blockBytes = 16; break;
                case 53: block = 12; blockBytes = 16; break;
                default: return -1;
            }
            long total = 0;
            for (int m = 0; m < Math.Max(1, mipCount); m++)
            {
                long w = Math.Max(1, width >> m), h = Math.Max(1, height >> m);
                if (block == 0) total += w * h * bytesPerPixel;
                else total += ((w + block - 1) / block) * ((h + block - 1) / block) * blockBytes;
            }
            return total;
        }
    }

    /// <summary>The list of textures in one bundle, with a small text cache file format.</summary>
    public sealed class BundleIndex
    {
        private const string Magic = "LMBI";
        private const int CacheVersion = 1;

        /// <summary>Size and time of the bundle file when it was indexed: the cache key.</summary>
        public long FileSize;
        public long FileTimeUtcTicks;
        public long BundleOffset;
        public string EngineVersion = "";
        public string Compression = "";
        public readonly List<TextureEntry> Textures = new List<TextureEntry>();
        /// <summary>What could not be read (not saved in the cache file).</summary>
        public readonly List<string> Problems = new List<string>();
        public int ObjectCount;

        public static BundleIndex Build(BundleFile bundle, bool forceFixedLayout = false)
        {
            var index = new BundleIndex();
            var fi = new FileInfo(bundle.FilePath);
            index.FileSize = fi.Length;
            index.FileTimeUtcTicks = fi.LastWriteTimeUtc.Ticks;
            index.BundleOffset = bundle.BundleOffset;
            index.EngineVersion = bundle.EngineVersion ?? "";
            index.Compression = bundle.DataCompression.ToString();

            foreach (var node in bundle.Nodes)
            {
                bool looksLikeData = node.Path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
                                     || node.Path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);
                if (!node.IsSerializedFile && looksLikeData) continue;
                SerializedFile file;
                try
                {
                    file = SerializedFile.Read(bundle, node.Offset, node.Size);
                }
                catch (Exception ex)
                {
                    if (node.IsSerializedFile) index.Problems.Add(node.Path + ": " + ex.Message);
                    continue;
                }
                index.ObjectCount += file.Objects.Length;
                foreach (var obj in file.Objects)
                {
                    if (obj.ClassId != SerializedFile.ClassIdTexture2D) continue;
                    try
                    {
                        var e = Texture2DReader.Read(bundle, node.Offset, file, obj, forceFixedLayout);
                        e.CabPath = node.Path;
                        if (e.IsInline)
                        {
                            e.DataFile = node.Path;
                        }
                        else if (e.StreamSize > 0)
                        {
                            var res = bundle.FindNode(e.StreamPath);
                            if (res == null)
                                index.Problems.Add(node.Path + " " + e.Name + ": stream file '" + e.StreamPath + "' is not in the bundle");
                            else if (e.StreamOffset < 0 || e.StreamOffset + e.StreamSize > res.Size)
                                index.Problems.Add(node.Path + " " + e.Name + ": stream range outside '" + res.Path + "'");
                            else
                            {
                                e.DataFile = res.Path;
                                e.DataOffset = res.Offset + e.StreamOffset;
                            }
                        }
                        index.Textures.Add(e);
                    }
                    catch (Exception ex)
                    {
                        index.Problems.Add(node.Path + " object " + obj.PathId.ToString(CultureInfo.InvariantCulture) + ": " + ex.Message);
                    }
                }
            }
            return index;
        }

        /// <summary>Indexes a loose serialized file (a game's sharedassets file). Stream data is looked for next to it.</summary>
        public static BundleIndex BuildLoose(string assetsPath, bool forceFixedLayout = false)
        {
            var index = new BundleIndex();
            var fi = new FileInfo(assetsPath);
            index.FileSize = fi.Length;
            index.FileTimeUtcTicks = fi.LastWriteTimeUtc.Ticks;
            index.Compression = "None";
            string dir = fi.DirectoryName ?? "";
            using (var src = new FileDataSource(assetsPath))
            {
                var file = SerializedFile.Read(src, 0, src.Length);
                index.EngineVersion = file.UnityVersion ?? "";
                index.ObjectCount = file.Objects.Length;
                var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var obj in file.Objects)
                {
                    if (obj.ClassId != SerializedFile.ClassIdTexture2D) continue;
                    try
                    {
                        var e = Texture2DReader.Read(src, 0, file, obj, forceFixedLayout);
                        e.CabPath = fi.Name;
                        if (e.IsInline)
                        {
                            e.DataFile = fi.Name;
                        }
                        else if (e.StreamSize > 0)
                        {
                            string name = Path.GetFileName(e.StreamPath.Replace('\\', '/'));
                            long size;
                            if (!sizes.TryGetValue(name, out size))
                            {
                                var rf = new FileInfo(Path.Combine(dir, name));
                                size = rf.Exists ? rf.Length : -1;
                                sizes[name] = size;
                            }
                            if (size < 0) index.Problems.Add(e.Name + ": stream file '" + name + "' not found");
                            else if (e.StreamOffset + e.StreamSize > size) index.Problems.Add(e.Name + ": stream range outside '" + name + "'");
                            else
                            {
                                e.DataFile = name;
                                e.DataOffset = e.StreamOffset;
                            }
                        }
                        index.Textures.Add(e);
                    }
                    catch (Exception ex)
                    {
                        index.Problems.Add("object " + obj.PathId.ToString(CultureInfo.InvariantCulture) + ": " + ex.Message);
                    }
                }
            }
            return index;
        }

        /// <summary>Reads one texture's image bytes (all mips). For a bundle pass the bundle; for loose files a source over <see cref="TextureEntry.DataFile"/>.</summary>
        public static byte[] Extract(IDataSource source, TextureEntry e)
        {
            if (e.DataOffset < 0 || e.DataSize <= 0) throw new InvalidOperationException("texture '" + e.Name + "' has no data location");
            if (e.DataSize > 0x7FFFFFC7) throw new NotSupportedException("texture over 2 GB");
            var bytes = new byte[e.DataSize];
            source.Read(e.DataOffset, bytes, 0, bytes.Length);
            return bytes;
        }

        /// <summary>The same, into a buffer the caller owns (no allocation).</summary>
        public static void Extract(IDataSource source, TextureEntry e, byte[] buffer, int offset)
        {
            if (e.DataOffset < 0 || e.DataSize <= 0) throw new InvalidOperationException("texture '" + e.Name + "' has no data location");
            source.Read(e.DataOffset, buffer, offset, (int)e.DataSize);
        }

        /// <summary>True when the file on disk is the one this index was made from.</summary>
        public bool Matches(string bundlePath, long bundleOffset = 0)
        {
            var fi = new FileInfo(bundlePath);
            return fi.Exists && fi.Length == FileSize && fi.LastWriteTimeUtc.Ticks == FileTimeUtcTicks && bundleOffset == BundleOffset;
        }

        // ---- cache file: tab-separated text, one header line, one line per texture ----

        public void Save(string path)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.Append(Magic).Append('\t').Append(CacheVersion.ToString(ci)).Append('\t')
              .Append(FileSize.ToString(ci)).Append('\t').Append(FileTimeUtcTicks.ToString(ci)).Append('\t')
              .Append(BundleOffset.ToString(ci)).Append('\t').Append(Escape(EngineVersion)).Append('\t')
              .Append(Escape(Compression)).Append('\t').Append(Textures.Count.ToString(ci)).Append('\n');
            sb.Append("#cab\tpathId\tname\twidth\theight\tformat\tmips\tcolorSpace\timages\tdimension\treadable\tinline\tdataFile\tdataOffset\tdataSize\tstreamPath\tstreamOffset\tcompleteImageSize\n");
            foreach (var e in Textures)
            {
                sb.Append(Escape(e.CabPath)).Append('\t').Append(e.PathId.ToString(ci)).Append('\t').Append(Escape(e.Name)).Append('\t')
                  .Append(e.Width.ToString(ci)).Append('\t').Append(e.Height.ToString(ci)).Append('\t').Append(e.Format.ToString(ci)).Append('\t')
                  .Append(e.MipCount.ToString(ci)).Append('\t').Append(e.ColorSpace.ToString(ci)).Append('\t').Append(e.ImageCount.ToString(ci)).Append('\t')
                  .Append(e.Dimension.ToString(ci)).Append('\t').Append(e.IsReadable ? '1' : '0').Append('\t').Append(e.IsInline ? '1' : '0').Append('\t')
                  .Append(Escape(e.DataFile)).Append('\t').Append(e.DataOffset.ToString(ci)).Append('\t').Append(e.DataSize.ToString(ci)).Append('\t')
                  .Append(Escape(e.StreamPath)).Append('\t').Append(e.StreamOffset.ToString(ci)).Append('\t').Append(e.CompleteImageSize.ToString(ci)).Append('\n');
            }
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, sb.ToString(), new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(tmp, path);
        }

        /// <summary>Returns null when the file is missing, from another cache version, or damaged.</summary>
        public static BundleIndex Load(string path)
        {
            if (!File.Exists(path)) return null;
            try
            {
                var ci = CultureInfo.InvariantCulture;
                string[] lines = File.ReadAllText(path, Encoding.UTF8).Split('\n');
                string[] h = lines[0].Split('\t');
                if (h.Length < 8 || h[0] != Magic || int.Parse(h[1], ci) != CacheVersion) return null;
                var index = new BundleIndex();
                index.FileSize = long.Parse(h[2], ci);
                index.FileTimeUtcTicks = long.Parse(h[3], ci);
                index.BundleOffset = long.Parse(h[4], ci);
                index.EngineVersion = Unescape(h[5]);
                index.Compression = Unescape(h[6]);
                int count = int.Parse(h[7], ci);
                for (int i = 1; i < lines.Length; i++)
                {
                    string line = lines[i];
                    if (line.Length == 0 || line[0] == '#') continue;
                    string[] f = line.Split('\t');
                    if (f.Length < 18) return null;
                    var e = new TextureEntry();
                    e.CabPath = Unescape(f[0]);
                    e.PathId = long.Parse(f[1], ci);
                    e.Name = Unescape(f[2]);
                    e.Width = int.Parse(f[3], ci);
                    e.Height = int.Parse(f[4], ci);
                    e.Format = int.Parse(f[5], ci);
                    e.MipCount = int.Parse(f[6], ci);
                    e.ColorSpace = int.Parse(f[7], ci);
                    e.ImageCount = int.Parse(f[8], ci);
                    e.Dimension = int.Parse(f[9], ci);
                    e.IsReadable = f[10] == "1";
                    e.IsInline = f[11] == "1";
                    e.DataFile = Unescape(f[12]);
                    e.DataOffset = long.Parse(f[13], ci);
                    e.DataSize = long.Parse(f[14], ci);
                    e.StreamPath = Unescape(f[15]);
                    e.StreamOffset = long.Parse(f[16], ci);
                    e.CompleteImageSize = uint.Parse(f[17], ci);
                    if (!e.IsInline) e.StreamSize = e.DataSize;
                    index.Textures.Add(e);
                }
                return index.Textures.Count == count ? index : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Escape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOfAny(new[] { '\t', '\n', '\r', '\\', '#' }) < 0) return s;
            var sb = new StringBuilder(s.Length + 8);
            foreach (char c in s)
            {
                switch (c)
                {
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '#': sb.Append("\\h"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        private static string Unescape(string s)
        {
            if (s.IndexOf('\\') < 0) return s;
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c != '\\' || i + 1 >= s.Length) { sb.Append(c); continue; }
                char n = s[++i];
                switch (n)
                {
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'h': sb.Append('#'); break;
                    default: sb.Append(n); break;
                }
            }
            return sb.ToString();
        }
    }
}
