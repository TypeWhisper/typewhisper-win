using System.Buffers.Binary;
using TypeWhisper.PluginSDK;

namespace TypeWhisper.PluginHost;

/// <summary>Encodes mono 16 kHz samples without platform codecs.</summary>
public static class PcmWaveEncoder
{
    /// <summary>Validates the upload size before allocating the encoded WAV.</summary>
    public static byte[] Encode(float[] samples, int maximumBytes = int.MaxValue)
        => Encode(samples.AsSpan(), maximumBytes);

    /// <summary>Encodes a slice without first copying its floating-point samples.</summary>
    public static byte[] Encode(ReadOnlySpan<float> samples, int maximumBytes = int.MaxValue)
    {
        if (samples.Length == 0) throw new ArgumentException("No audio captured.");
        if ((long)samples.Length * 2 + 44 > maximumBytes)
            throw new PluginRequestException("Recording exceeds the selected provider's upload limit. Use a shorter recording.", PluginRequestFailureKind.RequestTooLarge);
        // Written straight into the result: a five-hour file is 576 MB, and a stream's ToArray would copy it again.
        var bytes = new byte[44 + samples.Length * 2];
        "RIFF"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4), 36 + samples.Length * 2);
        "WAVEfmt "u8.CopyTo(bytes.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), 16000);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(28), 32000);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(34), 16);
        "data"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), samples.Length * 2);
        var data = bytes.AsSpan(44);
        for (var index = 0; index < samples.Length; index++)
        {
            var sample = samples[index];
            if (!float.IsFinite(sample)) throw new ArgumentException("Audio contains invalid samples.");
            BinaryPrimitives.WriteInt16LittleEndian(data[(index * 2)..],
                (short)Math.Clamp((int)Math.Round(Math.Clamp(sample, -1, 1) * 32768), short.MinValue, short.MaxValue));
        }
        return bytes;
    }

}
