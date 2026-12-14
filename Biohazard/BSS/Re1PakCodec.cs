// Re1PakCodec.cs
// Resident Evil 1 (PC) .PAK/.PCK background image decoder.
// The file is a headerless LZW-like bitstream that holds one TIM image.
// Ported from the decompression routine documented by Patrice Mandin
// (pmandin/reevengi-tools wiki, partly based on scummvm's LZW decoder).

namespace Tool_Hazard.Biohazard.BSS
{
    public static class Re1PakCodec
    {
        private const int MaxLength = 35024;      // dictionary size from the original decoder
        private const int ClearCode = 0x100;       // ends the stream
        private const int WidthIncrease = 0x101;   // code width grows by one bit
        private const int RestartCode = 0x102;     // dictionary restart
        private const int FirstCode = 0x103;       // first free dictionary slot
        private const int MaxOutput = 32 << 20;

        /// <summary>Decompresses a RE1 PC .PAK/.PCK file into its TIM image bytes.</summary>
        public static byte[] Decode(ReadOnlySpan<byte> source)
        {
            if (source.Length < 2)
                throw new InvalidDataException("PAK file is too small.");

            var reader = new MsbBitReader(source);
            var tableIndex = new int[MaxLength];
            var tableValue = new int[MaxLength];
            var stack = new int[MaxLength];
            var output = new MemoryStream();
            int last = 0;

            while (true)
            {
                Array.Clear(tableIndex);
                Array.Clear(tableValue);
                int nextFree = FirstCode;
                int bits = 9;
                int current = last = reader.ReadBits(bits);

                if (last == ClearCode)
                    break;

                output.WriteByte((byte)current);

                while (true)
                {
                    int code = reader.ReadBits(bits);

                    if (code == ClearCode)
                        return output.ToArray();

                    if (code == RestartCode)
                        break;

                    if (code == WidthIncrease)
                    {
                        bits++;
                        if (bits > 16)
                            throw new InvalidDataException("PAK code width grew beyond 16 bits.");
                        continue;
                    }

                    int top;
                    if (code >= nextFree)
                    {
                        // KwKwK case: the string is the previous one plus its first byte.
                        if (code > nextFree)
                            throw new InvalidDataException("PAK stream references an unknown dictionary entry.");
                        stack[0] = current;
                        top = Expand(stack, 1, last, tableIndex, tableValue);
                    }
                    else
                    {
                        top = Expand(stack, 0, code, tableIndex, tableValue);
                    }

                    current = stack[top];
                    for (int i = top; i >= 0; i--)
                        output.WriteByte((byte)stack[i]);

                    if (nextFree >= MaxLength)
                        throw new InvalidDataException("PAK dictionary overflow (corrupt stream).");
                    tableIndex[nextFree] = last;
                    tableValue[nextFree] = current;
                    nextFree++;
                    last = code;

                    if (output.Length > MaxOutput)
                        throw new InvalidDataException("PAK stream produced an implausibly large image.");
                }
            }

            return output.ToArray();
        }

        private static int Expand(int[] stack, int offset, int code, int[] tableIndex, int[] tableValue)
        {
            int guard = 0;
            while (code > 255)
            {
                if (code >= tableIndex.Length || ++guard > MaxLength)
                    throw new InvalidDataException("PAK dictionary chain is corrupt.");
                stack[offset++] = tableValue[code];
                code = tableIndex[code];
            }
            stack[offset] = code;
            return offset;
        }

        // MSB-first bit reader (the PAK bitstream stores the most significant bit first).
        private ref struct MsbBitReader
        {
            private readonly ReadOnlySpan<byte> _source;
            private int _offset;
            private int _current;
            private int _bitsLeft;

            public MsbBitReader(ReadOnlySpan<byte> source)
            {
                _source = source;
                _offset = 0;
                _current = 0;
                _bitsLeft = 0;
            }

            public int ReadBits(int count)
            {
                int value = 0;
                for (int i = 0; i < count; i++)
                {
                    if (_bitsLeft == 0)
                    {
                        _current = _offset < _source.Length ? _source[_offset++] : 0;
                        _bitsLeft = 8;
                    }
                    _bitsLeft--;
                    value = (value << 1) | ((_current >> _bitsLeft) & 1);
                }
                return value;
            }
        }
    }
}
