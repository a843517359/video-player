[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
$projectRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$sampleDirectory = Join-Path $projectRoot 'artifacts\smoke'
New-Item -ItemType Directory -Force -Path $sampleDirectory | Out-Null

# Generates an original ten-second, uncompressed AVI without needing FFmpeg or
# downloading third-party media. It exercises local playback and subtitles;
# use compressed H.264/HEVC/AV1 media to separately exercise hardware decoding.
if (-not ('SmokeAviWriter' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.IO;
using System.Text;

public static class SmokeAviWriter
{
    private static void FourCc(BinaryWriter writer, string text)
    {
        writer.Write(Encoding.ASCII.GetBytes(text));
    }

    public static void Write(string path)
    {
        const int width = 320, height = 180, rate = 5, count = 50;
        const int frameSize = width * height * 3;
        using (var output = new FileStream(path, FileMode.Create, FileAccess.Write))
        using (var writer = new BinaryWriter(output))
        {
            FourCc(writer, "RIFF"); writer.Write(0); FourCc(writer, "AVI ");
            FourCc(writer, "LIST"); writer.Write(192); FourCc(writer, "hdrl");
            FourCc(writer, "avih"); writer.Write(56);
            writer.Write(1000000 / rate); writer.Write(frameSize * rate);
            writer.Write(0); writer.Write(0x10); writer.Write(count); writer.Write(0);
            writer.Write(1); writer.Write(frameSize); writer.Write(width); writer.Write(height);
            for (int i = 0; i < 4; i++) writer.Write(0);
            FourCc(writer, "LIST"); writer.Write(116); FourCc(writer, "strl");
            FourCc(writer, "strh"); writer.Write(56);
            FourCc(writer, "vids"); FourCc(writer, "DIB "); writer.Write(0);
            writer.Write((short)0); writer.Write((short)0); writer.Write(0);
            writer.Write(1); writer.Write(rate); writer.Write(0); writer.Write(count);
            writer.Write(frameSize); writer.Write(-1); writer.Write(0);
            writer.Write((short)0); writer.Write((short)0);
            writer.Write((short)width); writer.Write((short)height);
            FourCc(writer, "strf"); writer.Write(40); writer.Write(40);
            writer.Write(width); writer.Write(height); writer.Write((short)1);
            writer.Write((short)24); writer.Write(0); writer.Write(frameSize);
            writer.Write(0); writer.Write(0); writer.Write(0); writer.Write(0);
            FourCc(writer, "LIST"); writer.Write(4 + count * (frameSize + 8));
            long moviStart = output.Position;
            FourCc(writer, "movi");
            var frame = new byte[frameSize];
            var offsets = new int[count];
            for (int index = 0; index < count; index++)
            {
                for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int pixel = (y * width + x) * 3;
                    bool box = Math.Abs(x - (20 + index * 5)) < 17 && y > 80 && y < 120;
                    frame[pixel] = box ? (byte)70 : (byte)(40 + x / 3);
                    frame[pixel + 1] = box ? (byte)220 : (byte)(35 + y / 2);
                    frame[pixel + 2] = box ? (byte)250 : (byte)(35 + index * 2);
                }
                offsets[index] = (int)(output.Position - moviStart);
                FourCc(writer, "00db"); writer.Write(frameSize); writer.Write(frame);
            }
            FourCc(writer, "idx1"); writer.Write(count * 16);
            for (int i = 0; i < count; i++)
            {
                FourCc(writer, "00db"); writer.Write(0x10);
                writer.Write(offsets[i]); writer.Write(frameSize);
            }
            long length = output.Length;
            output.Position = 4; writer.Write((int)(length - 8));
        }
    }
}
'@
}

$stem = Join-Path $sampleDirectory '同名字幕演示'
[SmokeAviWriter]::Write("$stem.avi")
@'
1
00:00:00,500 --> 00:00:04,500
自动加载成功：这是同文件夹同名的中文字幕。

2
00:00:05,000 --> 00:00:09,500
可切换英语字幕，或调整字幕时间偏移。
'@ | Set-Content -LiteralPath "$stem.zh-CN.srt" -Encoding UTF8
@'
1
00:00:00,500 --> 00:00:04,500
External English subtitles loaded from the video folder.

2
00:00:05,000 --> 00:00:09,500
Switch subtitle tracks to verify language selection.
'@ | Set-Content -LiteralPath "$stem.en.srt" -Encoding UTF8
Get-ChildItem -LiteralPath $sampleDirectory | Select-Object Name, Length
