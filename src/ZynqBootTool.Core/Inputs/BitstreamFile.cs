using System.Buffers.Binary;
using System.Text;
using ZynqBootTool.Core.Boot;

namespace ZynqBootTool.Core.Inputs;

/// <summary>Xilinx FPGA bitstream: a .bit file (header + big-endian payload) or a raw .bin payload.</summary>
public static class BitstreamFile
{
    private static readonly byte[] BitMagic = { 0x00, 0x09, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x0F, 0xF0, 0x00, 0x00, 0x01 };

    /// <summary>Header fields of a .bit file.</summary>
    public sealed record BitInfo(string Design, string Part, string Date, string Time, byte[] Payload);

    public static bool IsBitFile(ReadOnlySpan<byte> data) => data.Length > BitMagic.Length && data[..BitMagic.Length].SequenceEqual(BitMagic);

    /// <summary>Parses a .bit file; the payload is returned exactly as stored in the file (big-endian words).</summary>
    public static BitInfo ParseBit(byte[] data)
    {
        if (!IsBitFile(data))
        {
            throw new BootImageException("Not a Xilinx .bit file");
        }

        int p = BitMagic.Length;
        string design = "", part = "", date = "", time = "";
        while (true)
        {
            if (p >= data.Length)
            {
                throw new BootImageException("Truncated .bit file header");
            }

            char key = (char)data[p++];
            if (key == 'e')
            {
                if (p + 4 > data.Length)
                {
                    throw new BootImageException("Truncated .bit file header");
                }

                int len = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
                p += 4;
                if (len < 0 || p + len > data.Length)
                {
                    throw new BootImageException("Bitstream length in .bit header exceeds the file");
                }

                return new BitInfo(design, part, date, time, data.AsSpan(p, len).ToArray());
            }

            if (p + 2 > data.Length)
            {
                throw new BootImageException("Truncated .bit file header");
            }

            int n = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p));
            p += 2;
            if (p + n > data.Length)
            {
                throw new BootImageException("Truncated .bit file header");
            }

            string value = Encoding.ASCII.GetString(data, p, n).TrimEnd('\0');
            p += n;
            switch (key)
            {
                case 'a': design = value; break;
                case 'b': part = value; break;
                case 'c': date = value; break;
                case 'd': time = value; break;
                default: throw new BootImageException($"Unexpected section '{key}' in .bit header");
            }
        }
    }

    /// <summary>Swaps the bytes of every 32-bit word (big-endian bitstream words &lt;-&gt; little-endian partition words).</summary>
    public static byte[] SwapWords(ReadOnlySpan<byte> data)
    {
        if (data.Length % 4 != 0)
        {
            throw new BootImageException("Bitstream size is not a multiple of 4 bytes");
        }

        var r = new byte[data.Length];
        for (int i = 0; i < data.Length; i += 4)
        {
            r[i] = data[i + 3];
            r[i + 1] = data[i + 2];
            r[i + 2] = data[i + 1];
            r[i + 3] = data[i];
        }

        return r;
    }

    /// <summary>True if the data contains the sync word in file (big-endian) byte order: AA 99 55 66.</summary>
    public static bool HasBigEndianSyncWord(ReadOnlySpan<byte> data) =>
        data.IndexOf(new byte[] { 0xAA, 0x99, 0x55, 0x66 }) >= 0;

    /// <summary>
    /// Converts a bitstream file (.bit or raw .bin) to partition data as bootgen stores it: words byte-swapped and, for
    /// Zynq-7000, padded with NOP commands to a multiple of 32 bytes (a PCAP DMA requirement).
    /// </summary>
    public static byte[] ToPartitionData(byte[] file, BootArch arch)
    {
        byte[] payload = IsBitFile(file) ? ParseBit(file).Payload : file;
        if (payload.Length % 4 != 0)
        {
            throw new BootImageException("Bitstream size is not a multiple of 4 bytes");
        }

        byte[] swapped = SwapWords(payload);
        if (arch != BootArch.Zynq || swapped.Length % 32 == 0)
        {
            return swapped;
        }

        var padded = new byte[BootLayout.Align(swapped.Length, 32)];
        swapped.CopyTo(padded, 0);
        for (int i = swapped.Length; i < padded.Length; i += 4)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(padded.AsSpan(i), BootLayout.BitstreamNop);
        }

        return padded;
    }

    /// <summary>Partition data (little-endian words) back to the big-endian payload of a .bin file.</summary>
    public static byte[] FromPartitionData(ReadOnlySpan<byte> partitionData)
    {
        int len = partitionData.Length & ~3;
        return SwapWords(partitionData[..len]);
    }

    /// <summary>Builds a .bit file around a big-endian payload.</summary>
    public static byte[] BuildBit(byte[] payload, string design, string part, DateTime when)
    {
        var ms = new MemoryStream();
        ms.Write(BitMagic);
        void Field(char key, string value)
        {
            byte[] v = Encoding.ASCII.GetBytes(value + "\0");
            ms.WriteByte((byte)key);
            ms.WriteByte((byte)(v.Length >> 8));
            ms.WriteByte((byte)v.Length);
            ms.Write(v);
        }

        Field('a', design);
        Field('b', part);
        Field('c', when.ToString("yyyy/MM/dd", System.Globalization.CultureInfo.InvariantCulture));
        Field('d', when.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
        ms.WriteByte((byte)'e');
        var len = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)payload.Length);
        ms.Write(len);
        ms.Write(payload);
        return ms.ToArray();
    }
}
