using System;
using System.IO;

namespace LazyMonsters.BundleReading
{
    /// <summary>LZ4 block format decoder (the same format for LZ4 and LZ4HC). Written from the public format description.</summary>
    public static class Lz4
    {
        /// <summary>Decodes one LZ4 block. Returns the number of bytes written to <paramref name="dst"/>.</summary>
        public static int Decode(byte[] src, int srcOffset, int srcLength, byte[] dst, int dstOffset, int dstLength)
        {
            int s = srcOffset, sEnd = srcOffset + srcLength;
            int d = dstOffset, dEnd = dstOffset + dstLength;
            while (s < sEnd)
            {
                int token = src[s++];
                int lit = token >> 4;
                if (lit == 15)
                {
                    int b;
                    do
                    {
                        if (s >= sEnd) throw new InvalidDataException("LZ4: literal length runs past the input");
                        b = src[s++];
                        lit += b;
                    } while (b == 255);
                }
                if (lit > 0)
                {
                    if (s + lit > sEnd || d + lit > dEnd) throw new InvalidDataException("LZ4: literal run past the buffer");
                    Buffer.BlockCopy(src, s, dst, d, lit);
                    s += lit;
                    d += lit;
                }
                if (s >= sEnd) break; // the last sequence has literals only
                if (s + 2 > sEnd) throw new InvalidDataException("LZ4: match offset runs past the input");
                int offset = src[s] | (src[s + 1] << 8);
                s += 2;
                int m = d - offset;
                if (offset == 0 || m < dstOffset) throw new InvalidDataException("LZ4: match offset before the start of the output");
                int len = token & 15;
                if (len == 15)
                {
                    int b;
                    do
                    {
                        if (s >= sEnd) throw new InvalidDataException("LZ4: match length runs past the input");
                        b = src[s++];
                        len += b;
                    } while (b == 255);
                }
                len += 4;
                if (d + len > dEnd) throw new InvalidDataException("LZ4: match run past the output buffer");
                if (offset >= len)
                {
                    Buffer.BlockCopy(dst, m, dst, d, len);
                    d += len;
                }
                else
                {
                    int end = d + len;
                    while (d < end) dst[d++] = dst[m++]; // overlapping copy must go byte by byte
                }
            }
            return d - dstOffset;
        }
    }
}
