using System.Buffers.Binary;
using System.IO;
using System.Text;

// Tiny deterministic Matroska fixture writer: reuse the local AVC samples and
// add two PCM tracks plus named chapters. No external tools or network media.
internal static class FeatureFixtures
{
    internal static string Create(string mp4, string directory, bool monoSecondTrack = false)
    {
        var source = File.ReadAllBytes(mp4);
        var codec = Box(source, "avcC");
        var sizes = Box(source, "stsz");
        var media = Box(source, "mdat");
        var fixedSize = BinaryPrimitives.ReadUInt32BigEndian(sizes.AsSpan(4));
        var count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(sizes.AsSpan(8)));
        var samples = new List<byte[]>();
        var offset = 0;
        for (var i = 0; i < count; i++)
        {
            var size = checked((int)(fixedSize != 0 ? fixedSize : BinaryPrimitives.ReadUInt32BigEndian(sizes.AsSpan(12 + i * 4))));
            samples.Add(media.AsSpan(offset, size).ToArray());
            offset += size;
        }
        var header = Master(0x1A45DFA3, UInt(0x4286, 1), UInt(0x42F7, 1), UInt(0x42F2, 4), UInt(0x42F3, 8),
            Text(0x4282, "matroska"), UInt(0x4287, 4), UInt(0x4285, 2));
        var info = Master(0x1549A966, UInt(0x2AD7B1, 1_000_000), Float(0x4489, 10_000), Text(0x4D80, "LocalPlayer smoke"), Text(0x5741, "LocalPlayer smoke"));
        var video = Master(0xAE, UInt(0xD7, 1), UInt(0x73C5, 1), UInt(0x83, 1), Text(0x86, "V_MPEG4/ISO/AVC"),
            Element(0x63A2, codec), Master(0xE0, UInt(0xB0, 320), UInt(0xBA, 180)), UInt(0x23E383, 10_000_000_000UL / (ulong)count));
        byte[] Audio(int number, string language) => Master(0xAE, UInt(0xD7, (ulong)number), UInt(0x73C5, (ulong)number),
            UInt(0x83, 2), UInt(0x88, number == 2 ? 1UL : 0UL), Text(0x86, "A_PCM/INT/LIT"),
            Text(0x536E, "Smoke audio " + number), Text(0x22B59C, language),
            Master(0xE1, Float(0xB5, 44100), UInt(0x9F, monoSecondTrack && number == 3 ? 1UL : 2UL), UInt(0x6264, 16)));
        var tracks = Master(0x1654AE6B, video, Audio(2, "eng"), Audio(3, "jpn"));
        byte[] Chapter(ulong number, ulong start, string title) => Master(0xB6, UInt(0x73C4, number), UInt(0x91, start),
            Master(0x80, Text(0x85, title), Text(0x437C, "eng")));
        var chapters = Master(0x1043A770, Master(0x45B9, Chapter(1, 0, "Opening"), Chapter(2, 5_000_000_000, "Second half")));
        var children = new List<byte[]> { info, tracks, chapters };
        var nextVideo = 0;
        for (var second = 0; second < 10; second++)
        {
            var blocks = new List<byte[]> { UInt(0xE7, (ulong)(second * 1000)) };
            for (var frame = 0; frame < 10; frame++)
            {
                while (nextVideo < samples.Count && nextVideo * 10_000d / count < second * 1000 + (frame + 1) * 100)
                {
                    var time = (int)Math.Round(nextVideo * 10_000d / count) - second * 1000;
                    blocks.Add(Block(1, time, samples[nextVideo], IsKeyframe(samples[nextVideo], codec)));
                    nextVideo++;
                }
                var audioIndex = second * 10 + frame;
                blocks.Add(Block(2, frame * 100, Tone(audioIndex * 4410, 440), true));
                blocks.Add(Block(3, frame * 100, Tone(audioIndex * 4410, 660, monoSecondTrack), true));
            }
            children.Add(Master(0x1F43B675, blocks.ToArray()));
        }
        var path = Path.Combine(directory, monoSecondTrack ? "stereo-mono-audio.mkv" : "multi-audio-chapters.mkv");
        File.WriteAllBytes(path, Join(header, Master(0x18538067, children.ToArray())));
        return path;
    }

    private static byte[] Tone(int start, int frequency, bool mono = false)
    {
        var data = new byte[4410 * (mono ? 2 : 4)];
        for (var i = 0; i < 4410; i++)
        {
            var left = (short)(Math.Sin((start + i) * frequency * 2 * Math.PI / 44100) * 4000);
            var right = (short)(Math.Sin((start + i) * (frequency + 200) * 2 * Math.PI / 44100) * 4000);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * (mono ? 2 : 4)), left);
            if (!mono) BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 4 + 2), right);
        }
        return data;
    }

    private static bool IsKeyframe(byte[] sample, byte[] codec)
    {
        var lengthBytes = (codec[4] & 3) + 1;
        for (var at = 0; at + lengthBytes < sample.Length;)
        {
            var length = 0;
            for (var i = 0; i < lengthBytes; i++) length = (length << 8) | sample[at++];
            if (length <= 0 || at + length > sample.Length) return false;
            if ((sample[at] & 31) == 5) return true;
            at += length;
        }
        return false;
    }

    private static byte[] Box(byte[] bytes, string type)
    {
        var name = Encoding.ASCII.GetBytes(type);
        for (var i = 4; i < bytes.Length - 4; i++)
            if (bytes.AsSpan(i, 4).SequenceEqual(name))
            {
                var size = checked((int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i - 4)));
                if (size >= 8 && i - 4 + size <= bytes.Length) return bytes.AsSpan(i + 4, size - 8).ToArray();
            }
        throw new InvalidOperationException("Missing MP4 fixture box " + type);
    }

    private static byte[] Block(int track, int milliseconds, byte[] data, bool keyframe) =>
        Element(0xA3, Join([(byte)(0x80 | track), (byte)(milliseconds >> 8), (byte)milliseconds, keyframe ? (byte)0x80 : (byte)0], data));
    private static byte[] Text(uint id, string value) => Element(id, Encoding.UTF8.GetBytes(value));
    private static byte[] Float(uint id, double value)
    {
        var data = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(data, BitConverter.DoubleToInt64Bits(value));
        return Element(id, data);
    }
    private static byte[] UInt(uint id, ulong value)
    {
        var bytes = BitConverter.GetBytes(value).Reverse().SkipWhile((part, index) => part == 0 && index < 7).ToArray();
        return Element(id, bytes);
    }
    private static byte[] Master(uint id, params byte[][] children) => Element(id, Join(children));
    private static byte[] Element(uint id, byte[] data)
    {
        var idBytes = BitConverter.GetBytes(id).Reverse().SkipWhile(part => part == 0).ToArray();
        var lengthBytes = 1;
        while ((ulong)data.Length >= (1UL << (7 * lengthBytes)) - 1) lengthBytes++;
        var length = (ulong)(uint)data.Length | (1UL << (7 * lengthBytes));
        var sizeBytes = BitConverter.GetBytes(length).Reverse().TakeLast(lengthBytes).ToArray();
        return Join(idBytes, sizeBytes, data);
    }
    private static byte[] Join(params byte[][] arrays)
    {
        var result = new byte[arrays.Sum(array => array.Length)];
        var at = 0;
        foreach (var array in arrays) { array.CopyTo(result, at); at += array.Length; }
        return result;
    }
}
