/*
    The NtfsReader library.

    Copyright (C) 2008 Danny Couture

    This library is free software; you can redistribute it and/or
    modify it under the terms of the GNU Lesser General Public
    License as published by the Free Software Foundation; either
    version 2.1 of the License, or (at your option) any later version.

    This library is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the GNU
    Lesser General Public License for more details.

    You should have received a copy of the GNU Lesser General Public
    License along with this library; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301  USA
  
    For the full text of the license see the "License.txt" file.

    This library is based on the work of Jeroen Kessels, Author of JkDefrag.
    http://www.kessels.com/Jkdefrag/
    
    Special thanks goes to him.
  
    Danny Couture
    Software Architect
    mailto:zerk666@gmail.com
*/


using System.Linq;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Diagnostics;
using RawDiskLib;
using System.IO.Filesystem.Ntfs.Internal;
using System.Threading;

namespace System.IO.Filesystem.Ntfs
{
    /// <summary>
    /// Ntfs metadata reader.
    /// 
    /// This class is used to get files & directories information of an NTFS volume.
    /// This is a lot faster than using conventional directory browsing method
    /// particularly when browsing really big directories.
    /// </summary>
    /// <remarks>Admnistrator rights are required in order to use this method.</remarks>
    public partial class NtfsReader
    {
        /// <summary>
        /// NtfsReader constructor.
        /// </summary>
        /// <param name="driveInfo">The drive you want to read metadata from.</param>
        /// <param name="include">Information to retrieve from each node while scanning the disk</param>
        /// <remarks>Streams & Fragments are expensive to store in memory, if you don't need them, don't retrieve them.</remarks>
        public NtfsReader(DriveInfo driveInfo, RetrieveMode retrieveMode, CancellationToken cancelToken)
        {
            if (driveInfo == null)
            {
                throw new ArgumentNullException("driveInfo");
            }

            DriveInfo tmpDriveInfo = driveInfo;

            //try to find if the drive is mapped on a local volume
            if (driveInfo.DriveType == DriveType.Network)
            {
                tmpDriveInfo = ResolveLocalMapDrive(driveInfo);
            }

            _rootPath = tmpDriveInfo.Name;

            StringBuilder builder = new StringBuilder(1024);
            GetVolumeNameForVolumeMountPoint(tmpDriveInfo.RootDirectory.Name, builder, builder.Capacity);

            _driveInfo = driveInfo;
            _retrieveMode = retrieveMode;

            string volume = driveInfo.Name;

            if (builder != null)
            {
                string volumeName = builder.ToString().TrimEnd(new char[] { '\\' });
                if (!string.IsNullOrWhiteSpace(volumeName))
                {
                    volume = volumeName;
                }
            }

            _volumeHandle =
                CreateFile(
                    volume,
                    FileAccess.Read,
                    FileShare.All,
                    IntPtr.Zero,
                    FileMode.Open,
                    0,
                    IntPtr.Zero
                    );

            if (_volumeHandle == null || _volumeHandle.IsInvalid)
                throw new IOException(
                    string.Format(
                        "Unable to open volume {0}. Make sure it exists and that you have Administrator privileges.",
                        driveInfo
                    )
                );

            InitializeDiskInfo();

            _nodes = ProcessMft(cancelToken);

            //cleanup anything that isn't used anymore
            _nameIndex = null;

            rawDisk = new RawDisk(char.ToUpper(_driveInfo.Name[0]));

            //GC.Collect();
        }

        /// <summary>
        /// Get the drive on which this instance is bound to.
        /// </summary>
        public DriveInfo DriveInfo
        {
            get { return _driveInfo; }
        }

        /// <summary>
        /// Get information about the NTFS volume.
        /// </summary>
        public IDiskInfo DiskInfo
        {
            get { return _diskInfo; }
        }

        /// <summary>
        /// Get a single node that match exactly the given path
        /// </summary>
        public INode GetNode(string fullPath, CancellationToken cancelToken)
        {
            foreach (INode node in GetNodes(fullPath, cancelToken))
            {
                if (string.Equals(node.FullName, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    return node;
                }
            }
            return null;
        }

        /// <summary>
        /// Get all nodes under the specified rootPath.
        /// </summary>
        /// <param name="rootPath">The rootPath must at least contains the drive and may include any number of subdirectories. Wildcards aren't supported.</param>
        public List<INode> GetNodes(string rootPath, CancellationToken cancelToken)

        {
            Stopwatch stopwatch = new Stopwatch();
            stopwatch.Start();

            List<INode> nodes = new List<INode>();

            //TODO use Parallel.Net to process this when it becomes available
            UInt32 nodeCount = (UInt32)_nodes.Length;
            for (UInt32 i = 0; i < nodeCount; ++i)
            {
                if (_nodes[i].NameIndex != 0 && GetNodeFullNameCore(i).StartsWith(rootPath, StringComparison.InvariantCultureIgnoreCase))
                {
                    nodes.Add(new NodeWrapper(this, i, _nodes[i]));
                }
                if (cancelToken.IsCancellationRequested)
                {
                    break;
                }
            }

            stopwatch.Stop();

            Trace.WriteLine(
                string.Format(
                    "{0} node{1} have been retrieved in {2} ms",
                    nodes.Count,
                    nodes.Count > 1 ? "s" : string.Empty,
                    (float)stopwatch.ElapsedTicks / TimeSpan.TicksPerMillisecond
                )
            );

            return nodes;
        }

        public static int MaxClustersToRead = (((Int32.MaxValue / 4096) / 2) - 1);

		public IEnumerable<byte[]> ReadFileSafe(INode node)
		{
			// The clusters of a compressed or encrypted file hold compressed data or ciphertext, not the
			// file's contents, and the holes of a sparse file have no clusters (they read as zeros), which
			// the cluster reads below don't handle. So read those files through the file system instead.
			if ((node.Attributes & (Attributes.Compressed | Attributes.Encrypted | Attributes.SparseFile)) != 0)
			{
				foreach (byte[] chunk in ReadThroughFileSystem(node.FullName))
				{
					yield return chunk;
				}
				yield break;
			}

            if (node.Size == 0 || !node.Streams.Any())
            {
                yield break;
            }

            ulong fileBytesRemaining = node.Size;

            if (MaxClustersToRead == 0)
            {
                MaxClustersToRead = (((Int32.MaxValue / rawDisk.ClusterSize) / 2) - 1);
            }

            foreach (IStream stream in node.Streams)
            {
                ulong streamBytesRemaining = stream.Size; //  // This is probably superfluous
                ulong lastVcn = 0;

				// Bytes at or past the valid data length were never written. Windows reads them as zeros,
				// but their clusters still hold whatever was on the disk before, often parts of deleted files.
				ulong validDataLength = stream.InitializedSize;
				ulong streamOffset = 0;

				foreach (IFragment fragment in stream.Fragments)
				{
					if (fragment.Lcn == VIRTUALFRAGMENT)
					{
						continue;
					}

                    int clustersToRead = (int)(fragment.NextVcn - lastVcn);
                    long currentLcn = (long)fragment.Lcn;

					while (clustersToRead > 0)
					{
						byte[] chunk;
						ulong chunkStart = streamOffset;

						if (clustersToRead > MaxClustersToRead)
						{
							chunk = ReadValidClusters(currentLcn, MaxClustersToRead, chunkStart >= validDataLength);

							clustersToRead -= MaxClustersToRead;
							currentLcn += MaxClustersToRead;
						}
						else
						{
							chunk = ReadValidClusters(currentLcn, clustersToRead, chunkStart >= validDataLength);

                            if (chunk.Length != (clustersToRead * rawDisk.ClusterSize))
                            {
                                throw new DataMisalignedException("chunk.Length != (clustersToRead * rawDisk.ClusterSize)");
                            }

                            clustersToRead = 0;
                        }

                        ulong chunkSize = (ulong)chunk.LongLength;
                        ulong chunkBytesToRead = chunkSize;

                        if (chunkSize > fileBytesRemaining)
                        {
                            chunkBytesToRead = fileBytesRemaining;
                        }
                        else if (chunkSize > streamBytesRemaining) { throw new Exception("Need to handle this case."); } //chunkBytesToRead = streamBytesRemaining;								


						// The valid data length ends inside this chunk: zero the rest of it.
						if (chunkStart < validDataLength && validDataLength < chunkStart + chunkBytesToRead)
						{
							Array.Clear(chunk, (int)(validDataLength - chunkStart), (int)(chunkStart + chunkBytesToRead - validDataLength));
						}

						fileBytesRemaining = fileBytesRemaining - chunkBytesToRead;
						streamBytesRemaining = streamBytesRemaining - chunkBytesToRead; // This is probably superfluous
						streamOffset += chunkBytesToRead;

                        yield return chunk.Take((int)chunkBytesToRead).ToArray();
                    }

                    lastVcn = fragment.NextVcn;

                }
            }

            yield break;
        }

		/// <summary>
		/// Read <paramref name="count"/> clusters from the disk, or return zeros without reading when
		/// they lie wholly past the stream's valid data length: Windows reads those bytes as zeros.
		/// </summary>
		private byte[] ReadValidClusters(long lcn, int count, bool pastValidDataLength)
		{
			return pastValidDataLength
				? new byte[count * rawDisk.ClusterSize]
				: rawDisk.ReadClusters(lcn, count);
		}

		private static IEnumerable<byte[]> ReadThroughFileSystem(string path)
		{
			const int ChunkSize = 16 * 1024 * 1024;

            // NtfsReader declares its own FileMode/FileAccess/FileShare for CreateFile, so name the System.IO ones.
            using (FileStream stream = new FileStream(path, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite | System.IO.FileShare.Delete))
            {
                long remaining = stream.Length;
                while (remaining > 0)
                {
                    byte[] chunk = new byte[(int)Math.Min(ChunkSize, remaining)];
                    int filled = 0;
                    int read;
                    while (filled < chunk.Length && (read = stream.Read(chunk, filled, chunk.Length - filled)) > 0)
                    {
                        filled += read;
                    }

                    if (filled == 0)
                    {
                        yield break;
                    }

                    if (filled < chunk.Length)
                    {
                        Array.Resize(ref chunk, filled);
                    }

                    remaining -= filled;
                    yield return chunk;
                }
            }
        }

        public byte[] GetVolumeBitmap()
        {
            return _bitmapData;
        }

        #region IDisposable Members

        public void Dispose()
        {
            if (_volumeHandle != null)
            {
                _volumeHandle.Dispose();
                _volumeHandle = null;
            }

            if (rawDisk != null)
            {
                rawDisk.Dispose();
                rawDisk = null;
            }
        }

        #endregion
    }
}
