using System;
using System.Buffers.Binary;
using System.IO;

namespace Resgrid.Framework;

public static class G711Audio
{
	public static byte[] FromWaveOffset(byte[] wave, double seconds)
	{
		const int headerSize = 58;
		const int sampleRate = 8000;
		if (wave == null || !double.IsFinite(seconds) || seconds < 0 || wave.Length <= headerSize ||
			!wave.AsSpan(50, 4).SequenceEqual("data"u8))
			return null;
		var samples = BinaryPrimitives.ReadInt32LittleEndian(wave.AsSpan(54, 4));
		if (samples <= 0 || samples > wave.Length - headerSize || seconds >= samples / (double)sampleRate)
			return null;
		var offset = (int)(seconds * sampleRate);
		return offset == 0 ? wave : ToWave(wave.AsSpan(headerSize + offset, samples - offset).ToArray());
	}

	public static byte[] ToWave(byte[] mulaw)
	{
		var pad = mulaw.Length % 2;
		using var buffer = new MemoryStream(58 + mulaw.Length + pad);
		using var wave = new BinaryWriter(buffer);
		wave.Write("RIFF"u8);
		wave.Write(50 + mulaw.Length + pad);
		wave.Write("WAVEfmt "u8);
		wave.Write(18);
		wave.Write((ushort)7); // G.711 mu-law
		wave.Write((ushort)1);
		wave.Write(8000);
		wave.Write(8000);
		wave.Write((ushort)1);
		wave.Write((ushort)8);
		wave.Write((ushort)0);
		wave.Write("fact"u8);
		wave.Write(4);
		wave.Write(mulaw.Length);
		wave.Write("data"u8);
		wave.Write(mulaw.Length);
		wave.Write(mulaw);
		if (pad != 0)
			wave.Write((byte)0);
		return buffer.ToArray();
	}
}
