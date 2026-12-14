// AdtCodec.cs
// Resident Evil 2 (PC) .ADT background image decoder.
// Port of the reference unpacker documented by Patrice Mandin
// (pmandin/reevengi-tools wiki, ".ADT (Resident Evil 2 PC)").
//
// Layout: the first 32-bit word of the file is skipped, then the payload is a
// block-based adaptive Huffman-style bitstream. Each block carries three
// unpack tables (length code, literal/match code and match-distance code) and
// a run of image symbols. Matches copy from a 16 KB sliding window.
// The decoded data is either a TIM image or a raw 320x240 16-bit image.

namespace Tool_Hazard.Biohazard.BSS
{
    public static class AdtCodec
    {
        public const int RawImageWidth = 320;
        public const int RawImageHeight = 240;
        // The raw payload is a 320x256 16-bit buffer (163840 bytes); only 240 rows are visible.
        public const int RawBufferLength = 320 * 256 * 2;

        /// <summary>Decompresses a RE2 PC .ADT file. The result is a TIM image or a raw 163840-byte image.</summary>
        public static byte[] Decode(ReadOnlySpan<byte> file)
        {
            if (file.Length <= 4)
                throw new InvalidDataException("ADT file is too small.");

            var unpacker = new Unpacker(file.Slice(4).ToArray());
            return unpacker.Unpack();
        }

        /// <summary>True when the decoded ADT payload starts with a PlayStation TIM header.</summary>
        public static bool IsTimImage(ReadOnlySpan<byte> data) =>
            data.Length >= 8 &&
            data[0] == 0x10 && data[1] == 0x00 && data[2] == 0x00 && data[3] == 0x00;

        /// <summary>
        /// Converts a raw ADT payload to 320x240 RGB24 pixels.
        /// The buffer is a 256x256 block followed by a 128x128 block that holds the
        /// right 64 columns as two 64x128 halves (verified against the retail files).
        /// </summary>
        public static byte[] RawToRgb24(ReadOnlySpan<byte> raw)
        {
            if (raw.Length < RawBufferLength)
                throw new InvalidDataException($"Raw ADT image is {raw.Length} bytes, expected {RawBufferLength}.");

            static int Px(ReadOnlySpan<byte> d, int index) => d[index * 2] | (d[index * 2 + 1] << 8);

            var rgb = new byte[RawImageWidth * RawImageHeight * 3];
            for (int y = 0; y < RawImageHeight; y++)
            {
                for (int x = 0; x < RawImageWidth; x++)
                {
                    int index = x < 256
                        ? y * 256 + x
                        : 65536 + (y < 128 ? y * 128 + (x - 256) : (y - 128) * 128 + 64 + (x - 256));

                    int v = Px(raw, index);
                    int r5 = v & 0x1F;
                    int g5 = (v >> 5) & 0x1F;
                    int b5 = (v >> 10) & 0x1F;

                    int o = (y * RawImageWidth + x) * 3;
                    rgb[o + 0] = (byte)((r5 << 3) | (r5 >> 2));
                    rgb[o + 1] = (byte)((g5 << 3) | (g5 >> 2));
                    rgb[o + 2] = (byte)((b5 << 3) | (b5 >> 2));
                }
            }
            return rgb;
        }

        private sealed class UnpackArray
        {
            public readonly int Length;
            public readonly int[] Ptr16;     // 4 values per node index
            public readonly int[] Ptr8Start;
            public readonly int[] Ptr8Length;

            public UnpackArray(int length)
            {
                Length = length;
                Ptr16 = new int[8 * length];
                Ptr8Start = new int[length];
                Ptr8Length = new int[length];
            }

            public int Get16(int index) => index < Ptr16.Length ? Ptr16[index] : 0;

            public void Set16(int index, int value)
            {
                if ((uint)index >= (uint)Ptr16.Length)
                    throw new InvalidDataException("ADT unpack table overflow (corrupt stream).");
                Ptr16[index] = value;
            }
        }

        private sealed class Unpacker
        {
            private const int WindowSize = 0x4000; // 16 KB ring buffer
            private const int MaxOutput = 64 << 20;

            private readonly byte[] _source;
            private int _sourceOffset;
            private int _sourceBitsLeft;   // bits left in _sourceByte
            private int _sourceByte;

            private readonly MemoryStream _output = new();
            private readonly byte[] _window = new byte[WindowSize];
            private int _windowOffset;

            private readonly int[] _freq = new int[17];
            private readonly UnpackArray _lengthArray = new(16);
            private readonly UnpackArray _symbolArray = new(512);
            private readonly UnpackArray _distanceArray = new(16);

            public Unpacker(byte[] source) => _source = source;

            public byte[] Unpack()
            {
                InitTableData(_lengthArray);
                InitTableData(_symbolArray);
                InitTableData(_distanceArray);

                int blockLength = ReadBits(8) | (ReadBits(8) << 8);
                int guard = 0;

                while (blockLength > 0)
                {
                    if (++guard > 1_000_000)
                        throw new InvalidDataException("ADT stream does not terminate (corrupt file).");

                    InitBlock();
                    int symbolRoot = BuildTree(_symbolArray);
                    int distanceRoot = BuildTree(_distanceArray);

                    for (int i = 0; i < blockLength; i++)
                    {
                        int symbol = ReadTree(_symbolArray, symbolRoot);

                        if (symbol < 256)
                        {
                            _output.WriteByte((byte)symbol);
                            _window[_windowOffset] = (byte)symbol;
                            _windowOffset = (_windowOffset + 1) & (WindowSize - 1);
                        }
                        else
                        {
                            int count = symbol - 0xfd; // 3..258
                            int distanceCode = ReadTree(_distanceArray, distanceRoot);
                            int distance = 0;
                            if (distanceCode != 0)
                            {
                                int numBits = distanceCode - 1;
                                distance = ReadBits(numBits) & 0xffff;
                                distance += 1 << numBits;
                            }

                            int source = (_windowOffset - distance - 1) & (WindowSize - 1);
                            for (int n = 0; n < count; n++)
                            {
                                byte value = _window[source];
                                _output.WriteByte(value);
                                _window[_windowOffset] = value;
                                source = (source + 1) & (WindowSize - 1);
                                _windowOffset = (_windowOffset + 1) & (WindowSize - 1);
                            }
                        }

                        if (_output.Length > MaxOutput)
                            throw new InvalidDataException("ADT stream produced an implausibly large image.");
                    }

                    blockLength = ReadBits(8) | (ReadBits(8) << 8);
                }

                return _output.ToArray();
            }

            // ----- bit reader -------------------------------------------------

            private int ReadBits(int numBits)
            {
                int orMask = 0;
                int finalValue = _sourceByte;

                while (numBits > _sourceBitsLeft)
                {
                    numBits -= _sourceBitsLeft;
                    int andMask = (1 << _sourceBitsLeft) - 1;
                    andMask &= finalValue;
                    andMask <<= numBits;

                    if (_sourceOffset < _source.Length)
                        finalValue = _sourceByte = _source[_sourceOffset++];
                    else
                        finalValue = _sourceByte = 0;

                    _sourceBitsLeft = 8;
                    orMask |= andMask;
                }

                _sourceBitsLeft -= numBits;
                finalValue >>= _sourceBitsLeft;
                finalValue = (finalValue & ((1 << numBits) - 1)) | orMask;
                return finalValue;
            }

            private int ReadBit()
            {
                _sourceBitsLeft--;
                if (_sourceBitsLeft < 0)
                {
                    _sourceBitsLeft = 7;
                    _sourceByte = _sourceOffset < _source.Length ? _source[_sourceOffset++] : 0;
                }
                return (_sourceByte >> _sourceBitsLeft) & 1;
            }

            // ----- variable length integers -----------------------------------

            private int ReadBitfield()
            {
                int zeroBits = 0;
                int value = 1;

                while (ReadBit() == 0)
                {
                    zeroBits++;
                    if (zeroBits > 30)
                        throw new InvalidDataException("ADT bitfield is too long (corrupt stream).");
                }

                while (zeroBits > 0)
                {
                    value = ReadBit() + (value << 1);
                    zeroBits--;
                }

                return value;
            }

            private int ReadTree(UnpackArray array, int root)
            {
                int index = root;
                do
                {
                    index = ReadBit() != 0 ? array.Get16((index << 2) + 3) : array.Get16((index << 2) + 2);
                } while (index >= array.Length);
                return index;
            }

            // ----- table setup ------------------------------------------------

            private static void InitTableData(UnpackArray array)
            {
                for (int i = 0; i < array.Length; i++)
                {
                    array.Set16((i << 2), 0);
                    array.Set16((i << 2) + 1, -1);
                    array.Set16((i << 2) + 2, -1);
                    array.Set16((i << 2) + 3, -1);
                    array.Ptr8Start[i] = 0;
                    array.Ptr8Length[i] = 0;
                }

                for (int i = array.Length; i < array.Length * 2; i++)
                {
                    array.Set16((i << 2), 0);
                    array.Set16((i << 2) + 1, -1);
                    array.Set16((i << 2) + 2, -1);
                    array.Set16((i << 2) + 3, -1);
                }
            }

            // Assigns canonical code starts from the code lengths and their frequencies.
            private void AssignCodeStarts(UnpackArray array)
            {
                var starts = new int[18];
                for (int i = 0; i < 16; i++)
                    starts[i + 2] = (starts[i + 1] + _freq[i + 1]) << 1;

                for (int i = 0; i < 18; i++)
                {
                    int next = starts[i];
                    for (int j = 0; j < array.Length; j++)
                    {
                        if (array.Ptr8Length[j] == i)
                            array.Ptr8Start[j] = next++ & 0xffff;
                    }
                }
            }

            // Builds the binary decode tree for one table and returns its root index.
            private static int BuildTree(UnpackArray array)
            {
                int currentLength = array.Length;
                int currentArrayIndex = currentLength + 1;

                array.Set16((currentLength << 2) + 2, -1);
                array.Set16((currentLength << 2) + 3, -1);
                array.Set16((currentArrayIndex << 2) + 2, -1);
                array.Set16((currentArrayIndex << 2) + 3, -1);

                for (int i = 0; i < array.Length; i++)
                {
                    currentLength = array.Length;
                    int codeStart = array.Ptr8Start[i];
                    int codeLength = array.Ptr8Length[i];

                    for (int j = 0; j < codeLength; j++)
                    {
                        int mask = 1 << (codeLength - j - 1);
                        int branch = (mask & codeStart) != 0 ? 3 : 2;

                        if (j + 1 == codeLength)
                        {
                            array.Set16((currentLength << 2) + branch, i);
                            break;
                        }

                        if (array.Get16((currentLength << 2) + branch) == -1)
                        {
                            array.Set16((currentLength << 2) + branch, currentArrayIndex);
                            array.Set16((currentArrayIndex << 2) + 2, -1);
                            array.Set16((currentArrayIndex << 2) + 3, -1);
                            currentLength = currentArrayIndex++;
                        }
                        else
                        {
                            currentLength = array.Get16((currentLength << 2) + branch);
                        }
                    }
                }

                return array.Length;
            }

            private void CountFrequencies(UnpackArray array)
            {
                Array.Clear(_freq);
                for (int i = 0; i < array.Length; i++)
                {
                    int length = array.Ptr8Length[i];
                    if (length <= 16)
                        _freq[length]++;
                }
            }

            private void InitBlock()
            {
                // Table 1: code lengths of the symbol alphabet.
                ReadLengthTable(_lengthArray);
                CountFrequencies(_lengthArray);
                AssignCodeStarts(_lengthArray);
                int lengthRoot = BuildTree(_lengthArray);

                // Table 2: symbol code lengths, delta-encoded through table 1.
                var symbols = new int[_symbolArray.Length];
                int runBit = ReadBit();
                int j = 0;
                while (j < _symbolArray.Length)
                {
                    if (runBit != 0)
                    {
                        int run = ReadBitfield();
                        if (run > _symbolArray.Length - j)
                            throw new InvalidDataException("ADT symbol run exceeds the table (corrupt stream).");
                        for (int i = 0; i < run; i++)
                            symbols[j + i] = ReadTree(_lengthArray, lengthRoot);
                        j += run;
                        runBit = 0;
                        continue;
                    }

                    int zeroRun = ReadBitfield();
                    if (zeroRun > _symbolArray.Length - j)
                        throw new InvalidDataException("ADT symbol run exceeds the table (corrupt stream).");
                    j += zeroRun;
                    runBit = 1;
                }

                int previous = 0;
                for (int i = 0; i < _symbolArray.Length; i++)
                {
                    previous ^= symbols[i];
                    _symbolArray.Ptr8Length[i] = previous;
                }

                CountFrequencies(_symbolArray);
                AssignCodeStarts(_symbolArray);

                // Table 3: match distance code lengths.
                ReadLengthTable(_distanceArray);
                CountFrequencies(_distanceArray);
                AssignCodeStarts(_distanceArray);
            }

            private void ReadLengthTable(UnpackArray array)
            {
                int previous = 0;
                for (int i = 0; i < array.Length; i++)
                {
                    if (ReadBit() != 0)
                        array.Ptr8Length[i] = ReadBitfield() ^ previous;
                    else
                        array.Ptr8Length[i] = previous;
                    previous = array.Ptr8Length[i];
                }
            }
        }
    }
}
