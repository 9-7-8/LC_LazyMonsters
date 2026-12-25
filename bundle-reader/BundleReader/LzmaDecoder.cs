using System;
using System.IO;

namespace LazyMonsters.BundleReading
{
    /// <summary>
    /// LZMA decoder. A C# port of the reference decoder in the LZMA specification (LzmaSpec.cpp, part of the
    /// LZMA SDK by Igor Pavlov, which is in the public domain). Only decoding, only what a Unity bundle needs:
    /// a 5-byte property header followed by a raw LZMA stream whose unpacked size is known from outside.
    /// </summary>
    public sealed class LzmaDecoder
    {
        private const int NumBitModelTotalBits = 11;
        private const int NumMoveBits = 5;
        private const ushort ProbInit = (1 << NumBitModelTotalBits) / 2;
        private const uint TopValue = 1u << 24;

        private const int NumStates = 12;
        private const int NumPosBitsMax = 4;
        private const int NumLenToPosStates = 4;
        private const int EndPosModelIndex = 14;
        private const int NumFullDistances = 1 << (EndPosModelIndex >> 1);
        private const int NumAlignBits = 4;
        private const int MatchMinLen = 2;

        // range decoder
        private Stream _in;
        private long _inRemaining;
        private readonly byte[] _inBuf = new byte[1 << 16];
        private int _inPos, _inLen;
        private uint _range, _code;

        // output window
        private byte[] _win;
        private int _winSize;
        private int _winPos;
        private int _winFlushed;
        private bool _winFull;
        private Stream _out;
        private long _total;

        // models
        private readonly ushort[] _isMatch = new ushort[NumStates << NumPosBitsMax];
        private readonly ushort[] _isRep = new ushort[NumStates];
        private readonly ushort[] _isRepG0 = new ushort[NumStates];
        private readonly ushort[] _isRepG1 = new ushort[NumStates];
        private readonly ushort[] _isRepG2 = new ushort[NumStates];
        private readonly ushort[] _isRep0Long = new ushort[NumStates << NumPosBitsMax];
        private readonly ushort[] _posSlot = new ushort[NumLenToPosStates << 6];
        private readonly ushort[] _posDecoders = new ushort[1 + NumFullDistances - EndPosModelIndex];
        private readonly ushort[] _align = new ushort[1 << NumAlignBits];
        private readonly ushort[] _len = new ushort[LenProbs];
        private readonly ushort[] _repLen = new ushort[LenProbs];
        private ushort[] _lit;

        // length coder layout: [0] choice, [1] choice2, low 16*8, mid 16*8, high 256
        private const int LenLow = 2;
        private const int LenMid = LenLow + (1 << NumPosBitsMax) * 8;
        private const int LenHigh = LenMid + (1 << NumPosBitsMax) * 8;
        private const int LenProbs = LenHigh + 256;

        /// <summary>Decodes into memory. <paramref name="output"/> must have room for <paramref name="outSize"/> bytes at <paramref name="outOffset"/> = 0.</summary>
        public static void Decode(Stream input, long inputLength, byte[] output, int outSize)
        {
            var d = new LzmaDecoder();
            d.Run(input, inputLength, output, null, outSize);
        }

        /// <summary>Decodes to a stream, keeping only the dictionary window in memory.</summary>
        public static void Decode(Stream input, long inputLength, Stream output, long outSize)
        {
            var d = new LzmaDecoder();
            d.Run(input, inputLength, null, output, outSize);
        }

        private void Run(Stream input, long inputLength, byte[] memOut, Stream streamOut, long outSize)
        {
            _in = input;
            _inRemaining = inputLength;
            _inPos = _inLen = 0;

            int props = ReadByte();
            if (props >= 9 * 5 * 5) throw new InvalidDataException("LZMA: bad properties byte");
            int lc = props % 9;
            props /= 9;
            int lp = props % 5;
            int pb = props / 5;
            uint dictSize = 0;
            for (int i = 0; i < 4; i++) dictSize |= (uint)ReadByte() << (8 * i);
            if (dictSize < 4096) dictSize = 4096;

            if (memOut != null)
            {
                // The output array is the window: it never wraps, and nothing is copied twice.
                _win = memOut;
                _winSize = int.MaxValue;
                _out = null;
                if (outSize > memOut.Length) throw new ArgumentException("output array too small");
            }
            else
            {
                if (dictSize > 0x7FFFFFC7u) throw new InvalidDataException("LZMA: dictionary too large");
                _winSize = (int)dictSize;
                _win = new byte[_winSize];
                _out = streamOut;
            }
            _winPos = 0;
            _winFlushed = 0;
            _winFull = false;
            _total = 0;

            _lit = new ushort[0x300 << (lc + lp)];
            Fill(_lit); Fill(_isMatch); Fill(_isRep); Fill(_isRepG0); Fill(_isRepG1); Fill(_isRepG2);
            Fill(_isRep0Long); Fill(_posSlot); Fill(_posDecoders); Fill(_align); Fill(_len); Fill(_repLen);

            if (ReadByte() != 0) throw new InvalidDataException("LZMA: bad first byte of the range coder");
            _code = 0;
            for (int i = 0; i < 4; i++) _code = (_code << 8) | (uint)ReadByte();
            _range = 0xFFFFFFFF;

            uint rep0 = 0, rep1 = 0, rep2 = 0, rep3 = 0;
            int state = 0;
            int pbMask = (1 << pb) - 1;
            int lpMask = (1 << lp) - 1;
            ushort[] isMatch = _isMatch;

            while (_total < outSize)
            {
                int posState = (int)_total & pbMask;
                if (DecodeBit(isMatch, (state << NumPosBitsMax) + posState) == 0)
                {
                    // literal
                    int prev = (_total > 0) ? GetByte(1) : 0;
                    int litState = ((((int)_total & lpMask) << lc) + (prev >> (8 - lc))) * 0x300;
                    int symbol = 1;
                    ushort[] lit = _lit;
                    if (state >= 7)
                    {
                        int matchByte = GetByte(rep0 + 1);
                        do
                        {
                            int matchBit = (matchByte >> 7) & 1;
                            matchByte <<= 1;
                            int bit = DecodeBit(lit, litState + ((1 + matchBit) << 8) + symbol);
                            symbol = (symbol << 1) | bit;
                            if (matchBit != bit) break;
                        } while (symbol < 0x100);
                    }
                    while (symbol < 0x100) symbol = (symbol << 1) | DecodeBit(lit, litState + symbol);
                    PutByte((byte)symbol);
                    state = state < 4 ? 0 : (state < 10 ? state - 3 : state - 6);
                    continue;
                }

                int len;
                if (DecodeBit(_isRep, state) != 0)
                {
                    if (_total == 0) throw new InvalidDataException("LZMA: repeat match with an empty dictionary");
                    if (DecodeBit(_isRepG0, state) == 0)
                    {
                        if (DecodeBit(_isRep0Long, (state << NumPosBitsMax) + posState) == 0)
                        {
                            state = state < 7 ? 9 : 11;
                            PutByte(GetByte(rep0 + 1));
                            continue;
                        }
                    }
                    else
                    {
                        uint dist;
                        if (DecodeBit(_isRepG1, state) == 0) dist = rep1;
                        else
                        {
                            if (DecodeBit(_isRepG2, state) == 0) dist = rep2;
                            else { dist = rep3; rep3 = rep2; }
                            rep2 = rep1;
                        }
                        rep1 = rep0;
                        rep0 = dist;
                    }
                    len = DecodeLen(_repLen, posState);
                    state = state < 7 ? 8 : 11;
                }
                else
                {
                    rep3 = rep2; rep2 = rep1; rep1 = rep0;
                    len = DecodeLen(_len, posState);
                    state = state < 7 ? 7 : 10;
                    rep0 = DecodeDistance(len);
                    if (rep0 == 0xFFFFFFFF) break; // end marker
                }
                if (rep0 >= _total || (!_winFull && rep0 >= (uint)_winPos && _out != null))
                    throw new InvalidDataException("LZMA: match distance outside the dictionary");
                if (_out != null && rep0 >= (uint)_winSize)
                    throw new InvalidDataException("LZMA: match distance larger than the dictionary");
                len += MatchMinLen;
                if (len > outSize - _total) throw new InvalidDataException("LZMA: data runs past the stated size");
                CopyMatch(rep0 + 1, len);
            }

            if (_total != outSize) throw new InvalidDataException("LZMA: stream ended before the stated size");
            if (_out != null && _winPos > _winFlushed) _out.Write(_win, _winFlushed, _winPos - _winFlushed);
            _win = null;
            _lit = null;
        }

        private static void Fill(ushort[] a)
        {
            for (int i = 0; i < a.Length; i++) a[i] = ProbInit;
        }

        private int ReadByte()
        {
            if (_inPos >= _inLen)
            {
                if (_inRemaining <= 0) throw new EndOfStreamException("LZMA: input ended early");
                int want = (int)Math.Min(_inBuf.Length, _inRemaining);
                int got = _in.Read(_inBuf, 0, want);
                if (got <= 0) throw new EndOfStreamException("LZMA: input ended early");
                _inRemaining -= got;
                _inLen = got;
                _inPos = 0;
            }
            return _inBuf[_inPos++];
        }

        private int DecodeBit(ushort[] probs, int index)
        {
            uint v = probs[index];
            uint bound = (_range >> NumBitModelTotalBits) * v;
            int bit;
            if (_code < bound)
            {
                probs[index] = (ushort)(v + (((1u << NumBitModelTotalBits) - v) >> NumMoveBits));
                _range = bound;
                bit = 0;
            }
            else
            {
                probs[index] = (ushort)(v - (v >> NumMoveBits));
                _code -= bound;
                _range -= bound;
                bit = 1;
            }
            if (_range < TopValue)
            {
                _range <<= 8;
                _code = (_code << 8) | (uint)(_inPos < _inLen ? _inBuf[_inPos++] : ReadByte());
            }
            return bit;
        }

        private uint DecodeDirectBits(int numBits)
        {
            uint res = 0;
            do
            {
                _range >>= 1;
                _code -= _range;
                uint t = 0 - (_code >> 31);
                _code += _range & t;
                if (_range < TopValue)
                {
                    _range <<= 8;
                    _code = (_code << 8) | (uint)ReadByte();
                }
                res = (res << 1) + t + 1;
            } while (--numBits > 0);
            return res;
        }

        private int BitTree(ushort[] probs, int offset, int numBits)
        {
            int m = 1;
            for (int i = 0; i < numBits; i++) m = (m << 1) + DecodeBit(probs, offset + m);
            return m - (1 << numBits);
        }

        private int BitTreeReverse(ushort[] probs, int offset, int numBits)
        {
            int m = 1, sym = 0;
            for (int i = 0; i < numBits; i++)
            {
                int bit = DecodeBit(probs, offset + m);
                m = (m << 1) + bit;
                sym |= bit << i;
            }
            return sym;
        }

        private int DecodeLen(ushort[] p, int posState)
        {
            if (DecodeBit(p, 0) == 0) return BitTree(p, LenLow + (posState << 3), 3);
            if (DecodeBit(p, 1) == 0) return 8 + BitTree(p, LenMid + (posState << 3), 3);
            return 16 + BitTree(p, LenHigh, 8);
        }

        private uint DecodeDistance(int len)
        {
            int lenState = len > NumLenToPosStates - 1 ? NumLenToPosStates - 1 : len;
            int posSlot = BitTree(_posSlot, lenState << 6, 6);
            if (posSlot < 4) return (uint)posSlot;
            int numDirectBits = (posSlot >> 1) - 1;
            uint dist = (uint)(2 | (posSlot & 1)) << numDirectBits;
            if (posSlot < EndPosModelIndex)
                dist += (uint)BitTreeReverse(_posDecoders, (int)dist - posSlot, numDirectBits);
            else
            {
                dist += DecodeDirectBits(numDirectBits - NumAlignBits) << NumAlignBits;
                dist += (uint)BitTreeReverse(_align, 0, NumAlignBits);
            }
            return dist;
        }

        private byte GetByte(uint dist)
        {
            int i = _winPos - (int)dist;
            if (i < 0) i += _winSize;
            return _win[i];
        }

        private void PutByte(byte b)
        {
            _win[_winPos++] = b;
            _total++;
            if (_winPos == _winSize) FlushWindow();
        }

        private void FlushWindow()
        {
            _out.Write(_win, _winFlushed, _winPos - _winFlushed);
            _winPos = 0;
            _winFlushed = 0;
            _winFull = true;
        }

        private void CopyMatch(uint dist, int len)
        {
            int src = _winPos - (int)dist;
            if (src < 0) src += _winSize;
            if (src + len <= _winSize && _winPos + len < _winSize)
            {
                // no wrap on either side
                byte[] w = _win;
                int dst = _winPos;
                if (dist >= (uint)len)
                {
                    Buffer.BlockCopy(w, src, w, dst, len);
                }
                else
                {
                    int end = dst + len;
                    while (dst < end) w[dst++] = w[src++];
                }
                _winPos += len;
                _total += len;
                return;
            }
            for (int i = 0; i < len; i++)
            {
                byte b = _win[src++];
                if (src == _winSize) src = 0;
                PutByte(b);
            }
        }
    }
}
