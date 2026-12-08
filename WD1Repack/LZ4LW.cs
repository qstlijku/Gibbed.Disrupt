// PackLegion's LZ4LW (WDL scheme 3), copied unchanged from PackLegion_Decomp\PackLegion.Compression.Schemes\LZ4LW.cs
// for WD1Repack --mode lz4. Not WD1's scheme 3 (that is XMemCompress).
using System;
using System.IO;
using Gibbed.IO;

namespace PackLegion.Compression.Schemes;

public static class LZ4LW
{
	public static void Decompress(Stream input, int compressedSize, Stream output, int decompressedSize)
	{
		int headerSize;
		int safeDecodingDistance = ReadPackedS32(input, out headerSize);
		byte[] buffer = new byte[decompressedSize];
		int startOffset = decompressedSize - compressedSize + headerSize;
		input.Read(buffer, startOffset, compressedSize - headerSize);
		DecompressInPlace(buffer, startOffset, decompressedSize - safeDecodingDistance);
		output.Write(buffer, 0, decompressedSize);
	}

	private static void DecompressInPlace(byte[] buffer, int inputStartPosition, int safeDecodingOffset)
	{
		int inputPosition = inputStartPosition;
		int outputPosition = 0;
		while (outputPosition < safeDecodingOffset || outputPosition < inputPosition)
		{
			byte token = buffer[inputPosition++];
			int literalLength = token >> 4;
			if (literalLength == 15)
			{
				byte tempToken;
				do
				{
					tempToken = buffer[inputPosition++];
					literalLength += tempToken;
				}
				while (tempToken == byte.MaxValue);
			}
			if (literalLength > 0)
			{
				Buffer.BlockCopy(buffer, inputPosition, buffer, outputPosition, literalLength);
				inputPosition += literalLength;
				outputPosition += literalLength;
			}
			byte num = buffer[inputPosition++];
			byte offset2 = buffer[inputPosition++];
			int offset3 = num | (offset2 << 8);
			if (offset3 >= 57344)
			{
				int extra = buffer[inputPosition++];
				offset3 += extra << 13;
			}
			int matchLength = token & 0xF;
			if (matchLength == 15)
			{
				byte tempToken2;
				do
				{
					tempToken2 = buffer[inputPosition++];
					matchLength += tempToken2;
				}
				while (tempToken2 == byte.MaxValue);
			}
			matchLength += 4;
			for (int i = 0; i < matchLength; i++)
			{
				buffer[outputPosition] = buffer[outputPosition - offset3];
				outputPosition++;
			}
		}
	}

	public static byte[] Compress(byte[] input)
	{
		byte[] block = CompressBlock(input);
		using MemoryStream ms = new MemoryStream();
		WritePackedS32(ms, 16383);
		ms.Write(block, 0, block.Length);
		return ms.ToArray();
	}

	private static byte[] CompressBlock(byte[] input)
	{
		int n = input.Length;
		const int Window = 16383;
		const int HashSize = 1 << 16;
		const int MinMatch = 4;
		const int LastLiterals = 5;

		int[] hashTable = new int[HashSize];
		for (int i = 0; i < HashSize; i++) hashTable[i] = -1;

		using MemoryStream output = new MemoryStream();
		int pos = 0;
		int literalStart = 0;

		while (pos <= n - LastLiterals - MinMatch)
		{
			uint h = Hash4(input, pos);
			int candidate = hashTable[h];
			hashTable[h] = pos;

			int matchLen = 0;
			int matchOffset = 0;

			if (candidate >= 0 && pos - candidate <= Window)
			{
				int maxLen = Math.Min(n - pos, 0xFFFF + MinMatch);
				int len = 0;
				while (len < maxLen && input[candidate + len] == input[pos + len])
					len++;
				if (len >= MinMatch)
				{
					matchLen = len;
					matchOffset = pos - candidate;
				}
			}

			if (matchLen == 0)
			{
				pos++;
				continue;
			}

			EmitSequence(output, input, literalStart, pos - literalStart, matchOffset, matchLen);

			int end = pos + matchLen;
			pos++;
			for (; pos < end; pos++)
			{
				if (pos + MinMatch <= n)
					hashTable[Hash4(input, pos)] = pos;
			}
			literalStart = pos;
		}

		// Emit final literals (no match — loop exits when inputPosition reaches n)
		int remaining = n - literalStart;
		if (remaining > 0)
			EmitLiteralsOnly(output, input, literalStart, remaining);

		return output.ToArray();
	}

	private static void EmitSequence(MemoryStream output, byte[] input, int litStart, int litLen, int matchOffset, int matchLen)
	{
		int litNibble = Math.Min(litLen, 15);
		int matchNibble = Math.Min(matchLen - 4, 15);
		output.WriteByte((byte)((litNibble << 4) | matchNibble));

		if (litLen >= 15)
		{
			int rem = litLen - 15;
			while (rem >= 255) { output.WriteByte(255); rem -= 255; }
			output.WriteByte((byte)rem);
		}

		if (litLen > 0)
			output.Write(input, litStart, litLen);

		output.WriteByte((byte)(matchOffset & 0xFF));
		output.WriteByte((byte)((matchOffset >> 8) & 0xFF));

		if (matchLen - 4 >= 15)
		{
			int rem = matchLen - 4 - 15;
			while (rem >= 255) { output.WriteByte(255); rem -= 255; }
			output.WriteByte((byte)rem);
		}
	}

	private static void EmitLiteralsOnly(MemoryStream output, byte[] input, int start, int length)
	{
		int litNibble = Math.Min(length, 15);
		output.WriteByte((byte)(litNibble << 4));

		if (length >= 15)
		{
			int rem = length - 15;
			while (rem >= 255) { output.WriteByte(255); rem -= 255; }
			output.WriteByte((byte)rem);
		}

		output.Write(input, start, length);
	}

	private static uint Hash4(byte[] input, int pos)
	{
		uint v = (uint)(input[pos] | (input[pos + 1] << 8) | (input[pos + 2] << 16) | (input[pos + 3] << 24));
		return (v * 2654435761u) >> 16;
	}

	private static void WritePackedS32(Stream output, int value)
	{
		do
		{
			byte b = (byte)(value & 0x7F);
			value >>= 7;
			if (value != 0) b |= 0x80;
			output.WriteByte(b);
		} while (value != 0);
	}

	private static int ReadPackedS32(Stream input, out int read)
	{
		read = 1;
		byte b = input.ReadValueU8();
		int value = b & 0x7F;
		int shift = 7;
		while ((b & 0x80) != 0)
		{
			if (shift > 21)
			{
				throw new InvalidOperationException();
			}
			read++;
			b = input.ReadValueU8();
			value |= (b & 0x7F) << shift;
		}
		return value;
	}
}
