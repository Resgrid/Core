using System.IO;

namespace Resgrid.Framework;

public static class G711Audio
{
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
