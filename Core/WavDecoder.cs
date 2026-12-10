using System;
using System.IO;
using System.Text;

namespace SailwindNewYearFireworks.Core
{
    /// <summary>
    /// Minimal, allocation-safe RIFF/WAVE PCM decoder with zero UnityEngine dependency so
    /// embedded CC0 audio resources can be verified in offline smoke tests and loaded directly
    /// into Unity <c>AudioClip.Create</c> + <c>SetData</c> at runtime.
    /// Supports standard PCM (8/16/24/32-bit) and IEEE Float32 mono/stereo WAV files.
    /// </summary>
    public static class WavDecoder
    {
        public const int MaxWavBytes = 8 * 1024 * 1024;
        public const int MinSampleRate = 8000;
        public const int MaxSampleRate = 192000;
        public const int MaxChannels = 2;

        public static bool TryDecode(Stream stream, out float[] samples, out int channels, out int sampleRate, out string error)
        {
            samples = null;
            channels = 0;
            sampleRate = 0;
            error = null;

            if (stream == null || !stream.CanRead)
            {
                error = "Stream is null or unreadable.";
                return false;
            }

            try
            {
                byte[] bytes = ReadBoundedBytes(stream, MaxWavBytes);
                if (bytes == null)
                {
                    error = "WAV stream exceeds max allowed size.";
                    return false;
                }
                return TryDecode(bytes, out samples, out channels, out sampleRate, out error);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        public static bool TryDecode(byte[] data, out float[] samples, out int channels, out int sampleRate, out string error)
        {
            samples = null;
            channels = 0;
            sampleRate = 0;
            error = null;

            if (data == null || data.Length < 44)
            {
                error = "WAV data too short.";
                return false;
            }
            if (data.Length > MaxWavBytes)
            {
                error = "WAV data exceeds max allowed size.";
                return false;
            }

            if (ReadFourCC(data, 0) != "RIFF" || ReadFourCC(data, 8) != "WAVE")
            {
                error = "Missing RIFF/WAVE header.";
                return false;
            }

            bool hasFmt = false;
            ushort audioFormat = 0;
            ushort numChannels = 0;
            int sr = 0;
            ushort bitsPerSample = 0;

            int dataOffset = -1;
            int dataSize = 0;

            int pos = 12;
            while (pos + 8 <= data.Length)
            {
                string chunkId = ReadFourCC(data, pos);
                uint chunkSizeU = BitConverter.ToUInt32(data, pos + 4);
                pos += 8;

                if (chunkSizeU > (uint)(data.Length - pos))
                {
                    error = "Truncated chunk '" + chunkId + "'.";
                    return false;
                }

                int chunkSize = (int)chunkSizeU;
                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16)
                    {
                        error = "fmt chunk smaller than 16 bytes.";
                        return false;
                    }
                    audioFormat = BitConverter.ToUInt16(data, pos);
                    numChannels = BitConverter.ToUInt16(data, pos + 2);
                    sr = BitConverter.ToInt32(data, pos + 4);
                    bitsPerSample = BitConverter.ToUInt16(data, pos + 14);
                    hasFmt = true;
                }
                else if (chunkId == "data")
                {
                    dataOffset = pos;
                    dataSize = chunkSize;
                    if (hasFmt)
                        break;
                }

                // RIFF chunks are word-aligned (padded to even byte boundary)
                pos += chunkSize + (chunkSize & 1);
            }

            if (!hasFmt || dataOffset < 0 || dataSize <= 0)
            {
                error = "Missing fmt or data chunk.";
                return false;
            }

            if (numChannels < 1 || numChannels > MaxChannels)
            {
                error = "Unsupported channel count: " + numChannels;
                return false;
            }

            if (sr < MinSampleRate || sr > MaxSampleRate)
            {
                error = "Unsupported sample rate: " + sr;
                return false;
            }

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0 || (bitsPerSample % 8) != 0)
            {
                error = "Invalid bitsPerSample: " + bitsPerSample;
                return false;
            }

            int frameBytes = bytesPerSample * numChannels;
            int frameCount = dataSize / frameBytes;
            if (frameCount <= 0)
            {
                error = "WAV data chunk contains zero frames.";
                return false;
            }

            int totalSamples = frameCount * numChannels;
            float[] decoded = new float[totalSamples];

            if (audioFormat == 1 && bitsPerSample == 16)
            {
                int src = dataOffset;
                for (int i = 0; i < totalSamples; i++)
                {
                    short v = (short)(data[src] | (data[src + 1] << 8));
                    decoded[i] = v * (1.0f / 32768.0f);
                    src += 2;
                }
            }
            else if (audioFormat == 1 && bitsPerSample == 8)
            {
                int src = dataOffset;
                for (int i = 0; i < totalSamples; i++)
                {
                    decoded[i] = (data[src++] - 128) * (1.0f / 128.0f);
                }
            }
            else if (audioFormat == 1 && bitsPerSample == 24)
            {
                int src = dataOffset;
                for (int i = 0; i < totalSamples; i++)
                {
                    int v = data[src] | (data[src + 1] << 8) | (data[src + 2] << 16);
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    decoded[i] = v * (1.0f / 8388608.0f);
                    src += 3;
                }
            }
            else if (audioFormat == 3 && bitsPerSample == 32)
            {
                int src = dataOffset;
                for (int i = 0; i < totalSamples; i++)
                {
                    float f = BitConverter.ToSingle(data, src);
                    if (float.IsNaN(f) || float.IsInfinity(f)) f = 0f;
                    else if (f > 1f) f = 1f;
                    else if (f < -1f) f = -1f;
                    decoded[i] = f;
                    src += 4;
                }
            }
            else
            {
                error = "Unsupported WAV format=" + audioFormat + " bits=" + bitsPerSample;
                return false;
            }

            samples = decoded;
            channels = numChannels;
            sampleRate = sr;
            return true;
        }

        private static string ReadFourCC(byte[] data, int offset)
        {
            return Encoding.ASCII.GetString(data, offset, 4);
        }

        private static byte[] ReadBoundedBytes(Stream stream, int maxBytes)
        {
            if (stream.CanSeek && stream.Length > maxBytes)
                return null;

            using (var ms = new MemoryStream())
            {
                byte[] buffer = new byte[16384];
                int total = 0;
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    if (total > maxBytes)
                        return null;
                    ms.Write(buffer, 0, read);
                }
                return ms.ToArray();
            }
        }
    }
}
