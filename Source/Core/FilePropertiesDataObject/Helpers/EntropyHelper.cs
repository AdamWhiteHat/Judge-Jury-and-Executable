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
        private static ulong minimumSize = 1;

        #region IEnumerable Iteration

        public static double? CalculateFileEntropy(IEnumerable<byte[]> fileChunks, ulong fileSize)
        {
            if (fileChunks == null || !fileChunks.Any() || fileSize < minimumSize)
            {
                return null;
            }

            CancellationHelper.ThrowIfCancelled();

            ulong uncompressedLength = fileSize;
            ulong compressedLength = GetCompressedLength(fileChunks);

            double? result = null;
            if (compressedLength > 0)
            {
                result = CalculateRatio(uncompressedLength, compressedLength);
            }
            return result;
        }

        private static ulong GetCompressedLength(IEnumerable<byte[]> fileChunks)
        {
            ulong result = 0;

            try
            {
                using (MemoryStream outStream = new MemoryStream())
                {
                    using (GZipStream gzip = new GZipStream(outStream, CompressionLevel.Optimal, true))
                    {
                        foreach (byte[] chunk in fileChunks)
                        {
                            gzip.Write(chunk, 0, chunk.Length);
                        }
                    }
                    result = (ulong)outStream.Length;
                }
            }
            catch
            { }

            return result;
        }

        #endregion

        #region Static Array

        public static double? CalculateFileEntropy(byte[] fileBytes)
        {
            if (fileBytes == null || !fileBytes.Any() || (ulong)fileBytes.Length < minimumSize)
            {
                return null;
            }

            CancellationHelper.ThrowIfCancelled();

            ulong uncompressedLength = (ulong)fileBytes.Length;
            ulong compressedLength = GetCompressedLength(new List<byte[]> { fileBytes });

            double? result = null;
            if (compressedLength > 0)
            {
                result = CalculateRatio(uncompressedLength, compressedLength);
            }
            return result;
        }

        #endregion

        private static double CalculateRatio(ulong uncompressedLength, ulong compressedLength)
        {
            double result = (double)compressedLength / (double)uncompressedLength;
            result = result * 100;

            if (result > 100)
            {
                result = 100;
            }

            return result;
        }
    }
}
