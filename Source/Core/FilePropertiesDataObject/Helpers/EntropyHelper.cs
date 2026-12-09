using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Collections.Generic;

namespace FilePropertiesDataObject.Helpers
{
    public static class EntropyHelper
    {
        private static ulong maximumMemorySize = 0x7FFFFFC7;
        private static ulong minimumFileSize = 1;

        #region IEnumerable Iteration

        public static double? CalculateFileEntropy(IEnumerable<byte[]> fileChunks, ulong fileSize)
        {
            if (fileChunks == null || fileSize < minimumFileSize)
            {
                return null;
            }

            CancellationHelper.ThrowIfCancelled();

            ulong uncompressedLength = fileSize;
            ulong? compressedLength = GetCompressedLength(fileChunks, uncompressedLength);

            double? result = null;
            if (compressedLength.HasValue)
            {
                result = CalculateRatio(uncompressedLength, compressedLength.Value);
            }
            return result;
        }

        private static ulong? GetCompressedLength(IEnumerable<byte[]> fileChunks, ulong fileSize)
        {
            ulong? result = null;

            Stream outStream = null;
            try
            {
                if (fileSize < (maximumMemorySize - 1))
                {
                    outStream = new MemoryStream();
                }
                else
                {
                    outStream = new FileStream(Path.GetTempPath(), FileMode.Create, FileAccess.ReadWrite);
                }

                // We choose to use compression as a proxy for entropy.
                // This should get us closer to the theoretically ideal information entropy score than simply tallying bytes,
                // because tallying bytes fails to account for predictability of the next byte in the sequence.
                using (GZipStream gzip = new GZipStream(outStream, CompressionLevel.Optimal, true))
                {
                    foreach (byte[] chunk in fileChunks)
                    {
                        gzip.Write(chunk, 0, chunk.Length);
                    }
                }
                result = (ulong)outStream.Length;

                if (result >= 21) // So we dont underflow the result if gzip header size changes
                {
                    result = result - 21; // Subtract gzip header size
                }

            }
            catch
            {
                result = null;
            }
            finally
            {
                if (outStream != null)
                {
                    outStream.Dispose();
                }
            }

            return result;
        }

        #endregion

        #region Static Array

        public static double? CalculateFileEntropy(byte[] fileBytes)
        {
            if (fileBytes == null || (ulong)fileBytes.Length < minimumFileSize)
            {
                return null;
            }

            CancellationHelper.ThrowIfCancelled();

            ulong uncompressedLength = (ulong)fileBytes.Length;
            ulong? compressedLength = GetCompressedLength(new List<byte[]> { fileBytes }, uncompressedLength);

            double? result = null;
            if (compressedLength.HasValue)
            {
                result = CalculateRatio(uncompressedLength, compressedLength.Value);
            }
            return result;
        }

        #endregion

        private static double CalculateRatio(ulong uncompressedLength, ulong compressedLength)
        {
            double result = (double)compressedLength / (double)uncompressedLength;
            // We choose a percentage because it is most understandable. We encounter percentages all the time.
            // A range of 0-8 might be unexpected if we forget or are unaware that thats what shannon entropy is
            // A range of 0-1 might be understandable enough, but floating point type precision for various databases is varied and complex,
            // but most importantly: We wish to maintain backwards compatability with databases created from older versions.
            // We shouldnt break backwards compatability without a strong impetus to do so.
            result = result * 100;

            if (result > 100)
            {
                result = 100;
            }

            return result;
        }
    }
}
