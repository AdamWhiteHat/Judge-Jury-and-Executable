using System;
using System.Collections.Generic;

namespace FilePropertiesDataObject.Helpers
{
	/// <summary>
	/// Shannon entropy of a file's bytes, in bits per byte (0 to 8). Packed, compressed and
	/// encrypted data is near 8; typical code and resources are 4 to 6.5.
	/// </summary>
	/// <remarks>
	/// This used to store the gzip-compressed size as a percent of the file, read before the
	/// GZipStream was flushed (so most values were far too low); the chunked version also copied
	/// from the end of its buffer, so gzip got no data at all.
	/// </remarks>
	public static class EntropyHelper
	{
		private const ulong MinimumLength = 21;

		public static double? CalculateFileEntropy(IEnumerable<byte[]> fileChunks, ulong fileSize)
		{
			CancellationHelper.ThrowIfCancelled();
			if (fileChunks == null || fileSize < MinimumLength)
			{
				return null;
			}

			long[] counts = new long[256];
			ulong total = 0;
			ulong remaining = fileSize;
			foreach (byte[] chunk in fileChunks)
			{
				if (chunk == null)
				{
					continue;
				}
				CancellationHelper.ThrowIfCancelled();
				// the last chunk can be padded past the end of the file
				int length = (int)Math.Min((ulong)chunk.LongLength, remaining);
				Count(chunk, length, counts);
				total += (ulong)length;
				remaining -= (ulong)length;
				if (remaining == 0)
				{
					break;
				}
			}

			return Entropy(counts, total);
		}

		public static double? CalculateFileEntropy(byte[] fileBytes)
		{
			CancellationHelper.ThrowIfCancelled();
			if (fileBytes == null || (ulong)fileBytes.LongLength < MinimumLength)
			{
				return null;
			}

			long[] counts = new long[256];
			Count(fileBytes, fileBytes.Length, counts);
			return Entropy(counts, (ulong)fileBytes.LongLength);
		}

		private static void Count(byte[] bytes, int length, long[] counts)
		{
			for (int i = 0; i < length; i++)
			{
				counts[bytes[i]]++;
			}
		}

		private static double? Entropy(long[] counts, ulong total)
		{
			if (total < MinimumLength)
			{
				return null;
			}

			double result = 0;
			foreach (long count in counts)
			{
				if (count > 0)
				{
					double p = (double)count / total;
					result -= p * Math.Log(p, 2);
				}
			}
			return result;
		}
	}
}
