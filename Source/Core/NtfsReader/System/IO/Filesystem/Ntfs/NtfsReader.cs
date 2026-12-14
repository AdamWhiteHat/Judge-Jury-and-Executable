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
using System.Text;
using System.Threading;
using System.Collections;
using System.Diagnostics;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;
using System.IO.Filesystem.Ntfs.Internal;
using RawDiskLib;

namespace System.IO.Filesystem.Ntfs
{
    using Stream = System.IO.Filesystem.Ntfs.Internal.Stream;
    using Attribute = System.IO.Filesystem.Ntfs.Internal.Attribute;

    public sealed partial class NtfsReader : IDisposable
    {
        #region Constants

        public const UInt64 VIRTUALFRAGMENT = 18446744073709551615; // _UI64_MAX - 1 */
        private const UInt32 ROOTDIRECTORY = 5;

        private readonly byte[] BitmapMasks = new byte[] { 1, 2, 4, 8, 16, 32, 64, 128 };

        #endregion

        //we support map drive that are mapped on a local fixed disk
        //we will resolve the fixed drive and automatically fix paths
        //so everything should be transparent
        string _locallyMappedDriveRootPath;
        string _rootPath;
        SafeFileHandle _volumeHandle;
        DiskInfoWrapper _diskInfo;
        Node[] _nodes;
        internal StandardInformation[] _standardInformations;
        internal Stream[][] _streams;
        DriveInfo _driveInfo;
        List<string> _names = new List<string>();
        RetrieveMode _retrieveMode;
        byte[] _bitmapData;
        Stream _mftDataStream; // the $MFT $DATA runs, used to locate other files' extension records
        RawDisk rawDisk;

        //preallocate a lot of space for the strings to avoid too much dictionary resizing
        //use ordinal comparison to improve performance
        //this will be deallocated once the MFT reading is finished
        Dictionary<string, int> _nameIndex = new Dictionary<string, int>(128 * 1024, StringComparer.Ordinal);

        #region Events

        /// <summary>
        /// Raised once the bitmap data has been read.
        /// </summary>
        public event EventHandler BitmapDataAvailable;

        private void OnBitmapDataAvailable()
        {
            if (BitmapDataAvailable != null)
            { BitmapDataAvailable(this, EventArgs.Empty); }
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Try to resolve map drive if it points to a local volume.
        /// </summary>
        /// <param name="driveInfo"></param>
        /// <returns></returns>
        private DriveInfo ResolveLocalMapDrive(DriveInfo driveInfo)
        {
            StringBuilder remoteNameBuilder = new StringBuilder(2048);
            int len = remoteNameBuilder.MaxCapacity;

            //get the address on which the map drive is pointing
            WNetGetConnection(driveInfo.Name.TrimEnd(new char[] { '\\' }), remoteNameBuilder, ref len);

            string remoteName = remoteNameBuilder.ToString();
            if (string.IsNullOrEmpty(remoteName))
            { throw new Exception("The drive is neither a local drive nor a locally mapped network drive, can't open volume."); }

            //by getting all network shares on the local computer
            //we will be able to compare them with the remote address we found earlier.
            NetworkShare[] networkShares = EnumNetShares();

            for (int i = 0; i < networkShares.Length; ++i)
            {
                string networkShare =
                    string.Format(@"\\{0}\{1}", Environment.MachineName, networkShares[i].NetworkName);

                if (string.Equals(remoteName, networkShare, StringComparison.OrdinalIgnoreCase)
                    &&
                    Directory.Exists(networkShares[i].LocalPath))
                {
                    _locallyMappedDriveRootPath = networkShares[i].LocalPath;
                    break;
                }
            }

            if (_locallyMappedDriveRootPath == null)
            { throw new Exception("The drive is neither a local drive nor a locally mapped network drive, can't open volume."); }

            return new DriveInfo(Path.GetPathRoot(_locallyMappedDriveRootPath));
        }

        /// <summary>
        /// Allocate or retrieve an existing index for the particular string.
        /// </summary>
        ///<remarks>
        /// In order to mimize memory usage, we reuse string as much as possible.
        ///</remarks>
        private int GetNameIndex(string name)
        {
            int existingIndex;
            if (_nameIndex.TryGetValue(name, out existingIndex))
            { return existingIndex; }

            _names.Add(name);
            _nameIndex[name] = _names.Count - 1;

            return _names.Count - 1;
        }

        /// <summary>
        /// Get the string from our stringtable from the given index.
        /// </summary>
        internal string GetNameFromIndex(int nameIndex)
        {
            return nameIndex == 0 ? null : _names[nameIndex];
        }

        private Stream SearchStream(List<Stream> streams, AttributeType streamType)
        {
            //since the number of stream is usually small, we can afford O(n)
            foreach (Stream stream in streams)
            {
                if (stream.Type == streamType)
                { return stream; }
            }

            return null;
        }

        private Stream SearchStream(List<Stream> streams, AttributeType streamType, int streamNameIndex)
        {
            //since the number of stream is usually small, we can afford O(n)
            foreach (Stream stream in streams)
            {
                if (stream.Type == streamType && stream.NameIndex == streamNameIndex)
                { return stream; }
            }

            return null;
        }

        #endregion

        #region File Reading Wrappers

        private unsafe void ReadFile(byte* buffer, int len, UInt64 absolutePosition)
        {
            ReadFile(buffer, (UInt64)len, absolutePosition);
        }

        private unsafe void ReadFile(byte* buffer, UInt32 len, UInt64 absolutePosition)
        {
            ReadFile(buffer, (UInt64)len, absolutePosition);
        }

        private unsafe void ReadFile(byte* buffer, UInt64 len, UInt64 absolutePosition)
        {
            NativeOverlapped overlapped = new NativeOverlapped(absolutePosition);

            uint read;
            if (!ReadFile(_volumeHandle, (IntPtr)buffer, (uint)len, out read, ref overlapped))
            {
                return;
                //throw new Exception("Unable to read volume information");
            }

            if (read != (uint)len)
            {
                return;
                //throw new Exception("Unable to read volume information");
            }
        }

        #endregion

        #region Ntfs Interpretor

        /// <summary>
        /// Read the next contiguous block of information on disk
        /// </summary>
        private unsafe bool ReadNextChunk(
            byte* buffer,
            UInt32 bufferSize,
            UInt32 nodeIndex,
            int fragmentIndex,
            Stream dataStream,
            ref UInt64 BlockStart,
            ref UInt64 BlockEnd,
            ref UInt64 Vcn,
            ref UInt64 RealVcn
            )
        {
            BlockStart = nodeIndex;
            BlockEnd = BlockStart + bufferSize / _diskInfo.BytesPerMftRecord;
            if (BlockEnd > dataStream.Size * 8)
            { BlockEnd = dataStream.Size * 8; }

            UInt64 u1 = 0;

            int fragmentCount = dataStream.Fragments.Count;
            while (fragmentIndex < fragmentCount)
            {
                Fragment fragment = dataStream.Fragments[fragmentIndex];

                /* Calculate Inode at the end of the fragment. */
                u1 = (RealVcn + fragment.NextVcn - Vcn) * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster / _diskInfo.BytesPerMftRecord;

                if (u1 > nodeIndex)
                {
                    break;
                }

                do
                {
                    if (fragment.Lcn != VIRTUALFRAGMENT)
                    { RealVcn = RealVcn + fragment.NextVcn - Vcn; }

                    Vcn = fragment.NextVcn;

                    if (++fragmentIndex >= fragmentCount)
                    { break; }

                }
                while (fragment.Lcn == VIRTUALFRAGMENT);
            }

            if (fragmentIndex >= fragmentCount)
            { return false; }

            if (BlockEnd >= u1)
            { BlockEnd = u1; }

            ulong position =
                (dataStream.Fragments[fragmentIndex].Lcn - RealVcn) * _diskInfo.BytesPerSector *
                                _diskInfo.SectorsPerCluster + BlockStart * _diskInfo.BytesPerMftRecord;

            ReadFile(buffer, (BlockEnd - BlockStart) * _diskInfo.BytesPerMftRecord, position);

            return true;
        }

        /// <summary>
        /// Gather basic disk information we need to interpret data
        /// </summary>
        private unsafe void InitializeDiskInfo()
        {
            byte[] volumeData = new byte[512];

            fixed (byte* ptr = volumeData)
            {
                ReadFile(ptr, volumeData.Length, 0);

                BootSector* bootSector = (BootSector*)ptr;

                if (bootSector->Signature != 0x202020205346544E)
                { throw new Exception("This is not an NTFS disk."); }

                DiskInfoWrapper diskInfo = new DiskInfoWrapper();
                diskInfo.BytesPerSector = bootSector->BytesPerSector;
                diskInfo.SectorsPerCluster = bootSector->SectorsPerCluster;
                diskInfo.TotalSectors = bootSector->TotalSectors;
                diskInfo.MftStartLcn = bootSector->MftStartLcn;
                diskInfo.Mft2StartLcn = bootSector->Mft2StartLcn;
                diskInfo.ClustersPerMftRecord = bootSector->ClustersPerMftRecord;
                diskInfo.ClustersPerIndexRecord = bootSector->ClustersPerIndexRecord;

                if (bootSector->ClustersPerMftRecord >= 128)
                { diskInfo.BytesPerMftRecord = ((ulong)1 << (byte)(256 - (byte)bootSector->ClustersPerMftRecord)); }
                else
                { diskInfo.BytesPerMftRecord = diskInfo.ClustersPerMftRecord * diskInfo.BytesPerSector * diskInfo.SectorsPerCluster; }

                diskInfo.BytesPerCluster = (UInt64)diskInfo.BytesPerSector * (UInt64)diskInfo.SectorsPerCluster;

                if (diskInfo.SectorsPerCluster > 0)
                { diskInfo.TotalClusters = diskInfo.TotalSectors / diskInfo.SectorsPerCluster; }

                _diskInfo = diskInfo;
            }
        }

        /// <summary>
        /// Used to check/adjust data before we begin to interpret it
        /// </summary>
        private unsafe void FixupRawMftdata(byte* buffer, UInt64 len)
        {
            FileRecordHeader* ntfsFileRecordHeader = (FileRecordHeader*)buffer;

            if (ntfsFileRecordHeader->RecordHeader.Type != RecordType.File)
            { return; }

            UInt16* wordBuffer = (UInt16*)buffer;

            UInt16* UpdateSequenceArray = (UInt16*)(buffer + ntfsFileRecordHeader->RecordHeader.UsaOffset);
            UInt32 increment = (UInt32)_diskInfo.BytesPerSector / sizeof(UInt16);

            UInt32 Index = increment - 1;

            for (int i = 1; i < ntfsFileRecordHeader->RecordHeader.UsaCount; i++)
            {
                /* Check if we are inside the buffer. */
                if (Index * sizeof(UInt16) >= len)
                { throw new Exception("USA data indicates that data is missing, the MFT may be corrupt."); }

                // Check if the last 2 bytes of the sector contain the Update Sequence Number.
                if (wordBuffer[Index] != UpdateSequenceArray[0])
                { throw new Exception("USA fixup word is not equal to the Update Sequence Number, the MFT may be corrupt."); }

                /* Replace the last 2 bytes in the sector with the value from the Usa array. */
                wordBuffer[Index] = UpdateSequenceArray[i];
                Index = Index + increment;
            }
        }

        /// <summary>
        /// Decode the RunLength value.
        /// </summary>
        private static unsafe Int64 ProcessRunLength(byte* runData, UInt32 runDataLength, Int32 runLengthSize, ref UInt32 index)
        {
            Int64 runLength = 0;
            byte* runLengthBytes = (byte*)&runLength;
            for (int i = 0; i < runLengthSize; i++)
            {
                runLengthBytes[i] = runData[index];
                if (++index >= runDataLength)
                { throw new Exception("Datarun is longer than buffer, the MFT may be corrupt."); }
            }
            return runLength;
        }

        /// <summary>
        /// Decode the RunOffset value.
        /// </summary>
        private static unsafe Int64 ProcessRunOffset(byte* runData, UInt32 runDataLength, Int32 runOffsetSize, ref UInt32 index)
        {
            Int64 runOffset = 0;
            byte* runOffsetBytes = (byte*)&runOffset;

            int i;
            for (i = 0; i < runOffsetSize; i++)
            {
                runOffsetBytes[i] = runData[index];
                if (++index >= runDataLength)
                { throw new Exception("Datarun is longer than buffer, the MFT may be corrupt."); }
            }

            //process negative values
            if (runOffsetBytes[i - 1] >= 0x80)
            {
                while (i < 8)
                { runOffsetBytes[i++] = 0xFF; }
            }

            return runOffset;
        }

        /// <summary>
        /// Read the data that is specified in a RunData list from disk into memory,
        /// skipping the first Offset bytes.
        /// </summary>
        private unsafe byte[] ProcessNonResidentData(
            byte* RunData,
            UInt32 RunDataLength,
            UInt64 Offset,         /* Bytes to skip from begin of data. */
            UInt64 WantedLength    /* Number of bytes to read. */
            )
        {
            /* Sanity check. */
            if (RunData == null || RunDataLength == 0)
            { throw new Exception("nothing to read"); }

            if (WantedLength >= UInt32.MaxValue)
            { throw new Exception("too many bytes to read"); }

            /* We have to round up the WantedLength to the nearest sector. For some
               reason or other Microsoft has decided that raw reading from disk can
               only be done by whole sector, even though ReadFile() accepts it's
               parameters in bytes. */
            if (WantedLength % _diskInfo.BytesPerSector > 0)
            { WantedLength += _diskInfo.BytesPerSector - (WantedLength % _diskInfo.BytesPerSector); }

            /* Walk through the RunData and read the requested data from disk. */
            UInt32 Index = 0;
            Int64 Lcn = 0;
            Int64 Vcn = 0;

            byte[] buffer = new byte[WantedLength];

            fixed (byte* bufPtr = buffer)
            {
                while (RunData[Index] != 0)
                {
                    /* Decode the RunData and calculate the next Lcn. */
                    Int32 RunLengthSize = (RunData[Index] & 0x0F);
                    Int32 RunOffsetSize = ((RunData[Index] & 0xF0) >> 4);

                    if (++Index >= RunDataLength)
                    { throw new Exception("Error: datarun is longer than buffer, the MFT may be corrupt."); }

                    Int64 RunLength = ProcessRunLength(RunData, RunDataLength, RunLengthSize, ref Index);

                    Int64 RunOffset = ProcessRunOffset(RunData, RunDataLength, RunOffsetSize, ref Index);

                    // Ignore virtual extents.
                    if (RunOffset == 0 || RunLength == 0)
                    { continue; }

                    Lcn += RunOffset;
                    Vcn += RunLength;

                    /* Determine how many and which bytes we want to read. If we don't need
                       any bytes from this extent then loop. */
                    UInt64 ExtentVcn = (UInt64)((Vcn - RunLength) * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);
                    UInt64 ExtentLcn = (UInt64)(Lcn * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);
                    UInt64 ExtentLength = (UInt64)(RunLength * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);

                    if (Offset >= ExtentVcn + ExtentLength)
                    { continue; }

                    if (Offset > ExtentVcn)
                    {
                        ExtentLcn = ExtentLcn + Offset - ExtentVcn;
                        ExtentLength = ExtentLength - (Offset - ExtentVcn);
                        ExtentVcn = Offset;
                    }

                    if (Offset + WantedLength <= ExtentVcn)
                    { continue; }

                    if (Offset + WantedLength < ExtentVcn + ExtentLength)
                    { ExtentLength = Offset + WantedLength - ExtentVcn; }

                    if (ExtentLength == 0)
                    { continue; }

                    ReadFile(bufPtr + ExtentVcn - Offset, ExtentLength, ExtentLcn);
                }
            }

            return buffer;
        }

        /// <summary>
        /// Process each attributes and gather information when necessary
        /// </summary>
        private unsafe void ProcessAttributes(ref Node node, UInt32 nodeIndex, byte* ptr, UInt64 BufLength, UInt16 instance, int depth, List<Stream> streams, bool isMftNode, ref int currentNameType)
        {
            UInt32 attributeListOffset = UInt32.MaxValue;

            Attribute* attribute = null;
            for (uint AttributeOffset = 0; AttributeOffset < BufLength; AttributeOffset = AttributeOffset + attribute->Length)
            {
                attribute = (Attribute*)(ptr + AttributeOffset);

                // exit the loop if end-marker.
                if ((AttributeOffset + 4 <= BufLength) && (*(UInt32*)attribute == 0xFFFFFFFF))
                { break; }

                //make sure we did read the data correctly
                if ((AttributeOffset + 4 > BufLength) || attribute->Length < 3 || (AttributeOffset + attribute->Length > BufLength))
                { throw new Exception("Error: attribute in Inode %I64u is bigger than the data, the MFT may be corrupt."); }

                //attributes list needs to be processed at the end
                if (attribute->AttributeType == AttributeType.AttributeAttributeList)
                {
                    attributeListOffset = AttributeOffset;
                    continue;
                }

                /* If the Instance does not equal the AttributeNumber then ignore the attribute.
                   This is used when an AttributeList is being processed and we only want a specific
                   instance. */
                if ((instance != 65535) && (instance != attribute->AttributeNumber))
                { continue; }

                if (attribute->Nonresident == 0)
                {
                    ResidentAttribute* residentAttribute = (ResidentAttribute*)attribute;

                    switch (attribute->AttributeType)
                    {
                        case AttributeType.AttributeFileName:
                            AttributeFileName* attributeFileName = (AttributeFileName*)(ptr + AttributeOffset + residentAttribute->ValueOffset);

                            if (attributeFileName->ParentDirectory.InodeNumberHighPart > 0)
                            { throw new NotSupportedException("48 bits inode are not supported to reduce memory footprint."); }

                            if (node.Size == 0)  //missing file size
                            {
                                node.Size = attributeFileName->DataSize; //set file size if not already set
                            }

                            if (node.NameIndex == 0)
                            {
                                currentNameType = (int)attributeFileName->NameType;
                                node.NameIndex = GetNameIndex(new string(&attributeFileName->Name, 0, attributeFileName->NameLength));
                                node.ParentNodeIndex = attributeFileName->ParentDirectory.InodeNumberLowPart;
                            }
                            else
                            {
                                int attributeNameType = (int)attributeFileName->NameType;
                                // A name from an extension record (depth > 0) only replaces a DOS name, so a file
                                // with several hard links keeps the name its base record gives it.
                                bool replaceName = depth == 0
                                    ? (attributeNameType == 0 || currentNameType == 2)
                                    : (currentNameType == 2 && attributeNameType != 2);
                                if (replaceName)
                                {
                                    currentNameType = attributeNameType;
                                    node.NameIndex = GetNameIndex(new string(&attributeFileName->Name, 0, attributeFileName->NameLength));
                                    node.ParentNodeIndex = attributeFileName->ParentDirectory.InodeNumberLowPart;
                                }
                            }

                            break;

                        case AttributeType.AttributeStandardInformation:
                            AttributeStandardInformation* attributeStandardInformation = (AttributeStandardInformation*)(ptr + AttributeOffset + residentAttribute->ValueOffset);

                            node.Attributes |= (Attributes)attributeStandardInformation->FileAttributes;

                            if ((_retrieveMode & RetrieveMode.StandardInformations) == RetrieveMode.StandardInformations)
                            {
                                _standardInformations[nodeIndex] =
                                    new StandardInformation(
                                        attributeStandardInformation->CreationTime,
                                        attributeStandardInformation->LastAccessTime,
                                        attributeStandardInformation->FileChangeTime,
                                        attributeStandardInformation->MftChangeTime
                                    );
                            }

                            break;

                        case AttributeType.AttributeData:
                            node.Size = residentAttribute->ValueLength;
                            break;
                    }
                }
                else
                {
                    NonResidentAttribute* nonResidentAttribute = (NonResidentAttribute*)attribute;

                    //save the length (number of bytes) of the data.
                    if (attribute->AttributeType == AttributeType.AttributeData && node.Size == 0)
                    { node.Size = nonResidentAttribute->DataSize; }

                    if (streams != null)
                    {
                        //extract the stream name
                        int streamNameIndex = 0;
                        if (attribute->NameLength > 0)
                        { streamNameIndex = GetNameIndex(new string((char*)(ptr + AttributeOffset + attribute->NameOffset), 0, (int)attribute->NameLength)); }

                        //find or create the stream
                        Stream stream = SearchStream(streams, attribute->AttributeType, streamNameIndex);

                        if (stream == null)
                        {
                            stream = new Stream(streamNameIndex, attribute->AttributeType, nonResidentAttribute->DataSize);
                            streams.Add(stream);
                        }
                        else if (stream.Size == 0)
                        { stream.Size = nonResidentAttribute->DataSize; }

						// Only the attribute instance that starts at VCN 0 carries the sizes.
						if (nonResidentAttribute->StartingVcn == 0)
						{ stream.InitializedSize = nonResidentAttribute->InitializedSize; }

						//we need the fragment of the MFTNode so retrieve them this time
						//even if fragments aren't normally read
						if (isMftNode || (_retrieveMode & RetrieveMode.Fragments) == RetrieveMode.Fragments)
						{
							ProcessFragments(
								ref node,
								stream,
								ptr + AttributeOffset + nonResidentAttribute->RunArrayOffset,
								attribute->Length - nonResidentAttribute->RunArrayOffset,
                                nonResidentAttribute->StartingVcn
                            );
                        }
                    }
                }
            }

            // Attributes that don't fit in the base record are moved to extension records, which only the
            // $ATTRIBUTE_LIST points to. For the $MFT record, that is where $BITMAP and later $DATA runs live on a
            // large or fragmented volume. For other files it can hold their $DATA runs, alternate data streams
            // or file names. Without following it those attributes are missing.
            if (depth == 0 && attributeListOffset != UInt32.MaxValue)
            {
                attribute = (Attribute*)(ptr + attributeListOffset);

                if (attribute->Nonresident == 0)
                {
                    ResidentAttribute* residentAttribute = (ResidentAttribute*)attribute;
                    ProcessAttributeList(ref node, nodeIndex, ptr + attributeListOffset + residentAttribute->ValueOffset, residentAttribute->ValueLength, depth, streams, isMftNode, ref currentNameType);
                }
                else
                {
                    NonResidentAttribute* nonResidentAttribute = (NonResidentAttribute*)attribute;
                    byte[] listData = ProcessNonResidentData(
                        ptr + attributeListOffset + nonResidentAttribute->RunArrayOffset,
                        attribute->Length - nonResidentAttribute->RunArrayOffset,
                        0,
                        nonResidentAttribute->DataSize);

                    fixed (byte* listPtr = listData)
                    {
                        ProcessAttributeList(ref node, nodeIndex, listPtr, nonResidentAttribute->DataSize, depth, streams, isMftNode, ref currentNameType);
                    }
                }

                if (streams != null && streams.Count > 0)
                {
                    // The base record's attributes are processed before the extension records', so put each
                    // stream's fragments back in VCN order and put the unnamed $DATA stream first:
                    // Size and ReadFileSafe use the first stream.
                    foreach (Stream stream in streams)
                    {
                        if (stream._fragments != null)
                        { stream._fragments.Sort((x, y) => x.NextVcn.CompareTo(y.NextVcn)); }
                    }

                    Stream dataStream = SearchStream(streams, AttributeType.AttributeData, 0);
                    if (dataStream != null && streams[0] != dataStream)
                    {
                        streams.Remove(dataStream);
                        streams.Insert(0, dataStream);
                    }
                }
            }

            if (streams != null && streams.Count > 0)
            { node.Size = streams[0].Size; }
        }

        /// <summary>
        /// Follow the entries of an $ATTRIBUTE_LIST: read each extension record it references
        /// and process the specific attribute instance stored there.
        /// </summary>
        /// <remarks>
        /// A bad entry in the $MFT record's own list is fatal, because the MFT can't be read without it.
        /// For other files the entry is skipped: the volume is live, so an extension record can change
        /// between reading the base record and reading the extension record.
        /// </remarks>
        private unsafe void ProcessAttributeList(ref Node node, UInt32 nodeIndex, byte* ptr, UInt64 bufLength, int depth, List<Stream> streams, bool isMftNode, ref int currentNameType)
        {
            const UInt64 MinEntryLength = 0x1A; // fixed part of an ATTRIBUTE_LIST entry, before its name

            if (ptr == null || bufLength == 0)
            { return; }

            // Extension records live inside the MFT, so they are located through the $MFT $DATA runs
            // (while reading the $MFT record itself, the runs read so far).
            Stream mftDataStream = isMftNode ? SearchStream(streams, AttributeType.AttributeData) : _mftDataStream;
            if (mftDataStream == null)
            {
                if (isMftNode)
                { throw new Exception("Error: $ATTRIBUTE_LIST found but the $MFT $DATA stream is unknown, cannot locate extension records."); }
                return;
            }

            byte[] record = new byte[_diskInfo.BytesPerMftRecord];
            UInt64 loadedInode = UInt64.MaxValue;
            bool loadedIsValid = false;

            fixed (byte* recordPtr = record)
            {
                AttributeList* entry = null;
                for (UInt64 offset = 0; offset + MinEntryLength <= bufLength; offset += entry->Length)
                {
                    entry = (AttributeList*)(ptr + offset);

                    if (entry->Length < MinEntryLength || offset + entry->Length > bufLength)
                    {
                        if (isMftNode)
                        { throw new Exception("Error: $ATTRIBUTE_LIST entry is malformed, the MFT may be corrupt."); }
                        return;
                    }

                    UInt64 refInode = ((UInt64)entry->FileReferenceNumber.InodeNumberHighPart << 32) + entry->FileReferenceNumber.InodeNumberLowPart;

                    // Attributes stored in the base record were already processed.
                    if (refInode == nodeIndex)
                    { continue; }

                    // Consecutive entries usually point to the same extension record, so read each one once.
                    if (refInode != loadedInode)
                    {
                        loadedInode = refInode;
                        loadedIsValid = ReadExtensionRecord(recordPtr, refInode, entry->FileReferenceNumber.SequenceNumber, nodeIndex, mftDataStream, isMftNode);
                    }

                    if (!loadedIsValid)
                    { continue; }

                    FileRecordHeader* header = (FileRecordHeader*)recordPtr;
                    ProcessAttributes(ref node, nodeIndex, recordPtr + header->AttributeOffset, _diskInfo.BytesPerMftRecord - header->AttributeOffset, entry->Instance, depth + 1, streams, isMftNode, ref currentNameType);
                }
            }
        }

        /// <summary>
        /// Read MFT record <paramref name="inode"/> into <paramref name="buffer"/> and check that it is an
        /// extension record of <paramref name="baseInode"/>. Returns false if it isn't; for the $MFT it throws instead.
        /// </summary>
        private unsafe bool ReadExtensionRecord(byte* buffer, UInt64 inode, UInt16 sequenceNumber, UInt32 baseInode, Stream mftDataStream, bool isMftNode)
        {
            // Map the record's position in the MFT to a position on disk.
            UInt64 bytesPerCluster = (UInt64)_diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster;
            UInt64 recordOffset = inode * _diskInfo.BytesPerMftRecord;
            UInt64 targetVcn = recordOffset / bytesPerCluster;
            UInt64 vcn = 0;
            UInt64 position = 0;
            bool found = false;

            foreach (Fragment fragment in mftDataStream.Fragments)
            {
                if (targetVcn < fragment.NextVcn)
                {
                    if (fragment.Lcn != VIRTUALFRAGMENT)
                    {
                        position = (fragment.Lcn + (targetVcn - vcn)) * bytesPerCluster + (recordOffset % bytesPerCluster);
                        found = true;
                    }
                    break;
                }
                vcn = fragment.NextVcn;
            }

            if (!found)
            {
                if (isMftNode)
                { throw new Exception(string.Format("Error: extension record {0} of inode {1} is outside the known $MFT data, the MFT may be corrupt.", inode, baseInode)); }
                return false;
            }

            // ReadFile leaves the buffer unchanged when a read fails, so clear it first: zeros fail the checks below.
            for (UInt64 i = 0; i < _diskInfo.BytesPerMftRecord; i++)
            { buffer[i] = 0; }

            ReadFile(buffer, _diskInfo.BytesPerMftRecord, position);

            try
            { FixupRawMftdata(buffer, _diskInfo.BytesPerMftRecord); }
            catch (Exception) when (!isMftNode)
            { return false; } // the record was being written while it was read

            FileRecordHeader* header = (FileRecordHeader*)buffer;
            UInt64 recordBaseInode = ((UInt64)header->BaseFileRecord.InodeNumberHighPart << 32) + header->BaseFileRecord.InodeNumberLowPart;

            // The sequence number check rejects a record that was freed and reused after the list was read.
            bool isValid =
                header->RecordHeader.Type == RecordType.File
                && (header->Flags & 1) == 1
                && recordBaseInode == baseInode
                && header->AttributeOffset < _diskInfo.BytesPerMftRecord
                && (sequenceNumber == 0 || header->SequenceNumber == sequenceNumber);

            if (!isValid && isMftNode)
            { throw new Exception(string.Format("Error: extension record {0} does not belong to inode {1}, the MFT may be corrupt.", inode, baseInode)); }

            return isValid;
        }

        /// <summary>
        /// Process fragments for streams
        /// </summary>
        private unsafe void ProcessFragments(
            ref Node node,
            Stream stream,
            byte* runData,
            UInt32 runDataLength,
            UInt64 StartingVcn)
        {
            if (runData == null)
            { return; }

            /* Walk through the RunData and add the extents. */
            uint index = 0;
            Int64 lcn = 0;
            Int64 vcn = (Int64)StartingVcn;
            int runOffsetSize = 0;
            int runLengthSize = 0;

            while (runData[index] != 0)
            {
                /* Decode the RunData and calculate the next Lcn. */
                runLengthSize = (runData[index] & 0x0F);
                runOffsetSize = ((runData[index] & 0xF0) >> 4);

                if (++index >= runDataLength)
                { throw new Exception("Error: datarun is longer than buffer, the MFT may be corrupt."); }

                Int64 runLength = ProcessRunLength(runData, runDataLength, runLengthSize, ref index);
                Int64 runOffset = ProcessRunOffset(runData, runDataLength, runOffsetSize, ref index);

                lcn += runOffset;
                vcn += runLength;

                /* Add the size of the fragment to the total number of clusters.
                   There are two kinds of fragments: real and virtual. The latter do not
                   occupy clusters on disk, but are information used by compressed
                   and sparse files. */
                if (runOffset != 0)
                { stream.Clusters += (UInt64)runLength; }

                stream.Fragments.Add(
                    new Fragment(
                        runOffset == 0 ? VIRTUALFRAGMENT : (UInt64)lcn,
                        (UInt64)vcn
                    )
                );
            }
        }

        /// <summary>
        /// Process an actual MFT record from the buffer
        /// </summary>
        private unsafe bool ProcessMftRecord(byte* buffer, UInt64 length, UInt32 nodeIndex, out Node node, List<Stream> streams, bool isMftNode)
        {
            node = new Node();

            FileRecordHeader* ntfsFileRecordHeader = (FileRecordHeader*)buffer;

            node.MFTRecordNumber = ntfsFileRecordHeader->MFTRecordNumber;

            node.SequenceNumber = ntfsFileRecordHeader->SequenceNumber;

            if (ntfsFileRecordHeader->RecordHeader.Type != RecordType.File)
            { return false; }

            //the inode is not in use
            if ((ntfsFileRecordHeader->Flags & 1) != 1)
            { return false; }

            UInt64 baseInode = ((UInt64)ntfsFileRecordHeader->BaseFileRecord.InodeNumberHighPart << 32) + ntfsFileRecordHeader->BaseFileRecord.InodeNumberLowPart;

            //This is an inode extension used in an AttributeAttributeList of another inode, don't parse it
            if (baseInode != 0)
            { return false; }

            if (ntfsFileRecordHeader->AttributeOffset >= length)
            { throw new Exception("Error: attributes in Inode %I64u are outside the FILE record, the MFT may be corrupt."); }

            if (ntfsFileRecordHeader->BytesInUse > length)
            { throw new Exception("Error: in Inode %I64u the record is bigger than the size of the buffer, the MFT may be corrupt."); }

            //make the file appear in the rootdirectory by default
            node.ParentNodeIndex = ROOTDIRECTORY;

            if ((ntfsFileRecordHeader->Flags & 2) == 2)
            { node.Attributes |= Attributes.Directory; }

            int currentNameType = -1;
            ProcessAttributes(ref node, nodeIndex, buffer + ntfsFileRecordHeader->AttributeOffset, length - ntfsFileRecordHeader->AttributeOffset, 65535, 0, streams, isMftNode, ref currentNameType);

            return true;
        }

        /// <summary>
        /// Process the bitmap data that contains information on inode usage.
        /// </summary>
        private unsafe byte[] ProcessBitmapData(List<Stream> streams)
        {
            UInt64 Vcn = 0;
            UInt64 MaxMftBitmapBytes = 0;

            Stream bitmapStream = SearchStream(streams, AttributeType.AttributeBitmap);
            if (bitmapStream == null)
            { throw new Exception("No Bitmap Data"); }

            foreach (Fragment fragment in bitmapStream.Fragments)
            {
                if (fragment.Lcn != VIRTUALFRAGMENT)
                {
                    MaxMftBitmapBytes += (fragment.NextVcn - Vcn) * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster;
                }

                Vcn = fragment.NextVcn;
            }

            byte[] bitmapData = new byte[MaxMftBitmapBytes];

            fixed (byte* bitmapDataPtr = bitmapData)
            {
                Vcn = 0;
                UInt64 RealVcn = 0;

                foreach (Fragment fragment in bitmapStream.Fragments)
                {
                    if (fragment.Lcn != VIRTUALFRAGMENT)
                    {
                        ReadFile(
                            bitmapDataPtr + RealVcn * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster,
                            (fragment.NextVcn - Vcn) * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster,
                            fragment.Lcn * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster
                            );

                        RealVcn = RealVcn + fragment.NextVcn - Vcn;
                    }

                    Vcn = fragment.NextVcn;
                }
            }

            return bitmapData;
        }

        /// <summary>
        /// Begin the process of interpreting MFT data
        /// </summary>
        private unsafe Node[] ProcessMft(CancellationToken cancelToken)
        {
            //64 KB seems to be optimal for Windows XP, Vista is happier with 256KB...
            uint bufferSize = (Environment.OSVersion.Version.Major >= 6 ? 256u : 64u) * 1024;

            byte[] data = new byte[bufferSize];

            fixed (byte* buffer = data)
            {
                //Read the $MFT record from disk into memory, which is always the first record in the MFT. 
                ReadFile(buffer, _diskInfo.BytesPerMftRecord, _diskInfo.MftStartLcn * _diskInfo.BytesPerSector * _diskInfo.SectorsPerCluster);

                //Fixup the raw data from disk. This will also test if it's a valid $MFT record.
                FixupRawMftdata(buffer, _diskInfo.BytesPerMftRecord);

                List<Stream> mftStreams = new List<Stream>();

                if ((_retrieveMode & RetrieveMode.StandardInformations) == RetrieveMode.StandardInformations)
                {
                    _standardInformations = new StandardInformation[1]; //allocate some space for $MFT record
                }

                Node mftNode;
                if (!ProcessMftRecord(buffer, _diskInfo.BytesPerMftRecord, 0, out mftNode, mftStreams, true))
                { throw new Exception("Can't interpret Mft Record"); }

                //the bitmap data contains all used inodes on the disk
                _bitmapData = ProcessBitmapData(mftStreams);

                OnBitmapDataAvailable();

                Stream dataStream = SearchStream(mftStreams, AttributeType.AttributeData);
                _mftDataStream = dataStream;

                UInt32 maxInode = (UInt32)_bitmapData.Length * 8;
                if (maxInode > (UInt32)(dataStream.Size / _diskInfo.BytesPerMftRecord))
                {
                    maxInode = (UInt32)(dataStream.Size / _diskInfo.BytesPerMftRecord);
                }

                Node[] nodes = new Node[maxInode];
                nodes[0] = mftNode;

                if ((_retrieveMode & RetrieveMode.StandardInformations) == RetrieveMode.StandardInformations)
                {
                    StandardInformation mftRecordInformation = _standardInformations[0];
                    _standardInformations = new StandardInformation[maxInode];
                    _standardInformations[0] = mftRecordInformation;
                }

                if ((_retrieveMode & RetrieveMode.Streams) == RetrieveMode.Streams)
                {
                    _streams = new Stream[maxInode][];
                }

                /* Read and process all the records in the MFT. The records are read into a
                   buffer and then given one by one to the InterpretMftRecord() subroutine. */

                UInt64 BlockStart = 0, BlockEnd = 0;
                UInt64 RealVcn = 0, Vcn = 0;

                Stopwatch stopwatch = new Stopwatch();
                stopwatch.Start();

                ulong totalBytesRead = 0;
                int fragmentIndex = 0;
                int fragmentCount = dataStream.Fragments.Count;
                for (UInt32 nodeIndex = 1; nodeIndex < maxInode; nodeIndex++)
                {
                    // Ignore the Inode if the bitmap says it's not in use.
                    if ((_bitmapData[nodeIndex >> 3] & BitmapMasks[nodeIndex % 8]) == 0)
                    {
                        continue;
                    }

                    if (nodeIndex >= BlockEnd)
                    {
                        if (!ReadNextChunk(
                                buffer,
                                bufferSize,
                                nodeIndex,
                                fragmentIndex,
                                dataStream,
                                ref BlockStart,
                                ref BlockEnd,
                                ref Vcn,
                                ref RealVcn))
                            break;

                        totalBytesRead += (BlockEnd - BlockStart) * _diskInfo.BytesPerMftRecord;
                    }

                    FixupRawMftdata(
                            buffer + (nodeIndex - BlockStart) * _diskInfo.BytesPerMftRecord,
                            _diskInfo.BytesPerMftRecord
                        );

                    List<Stream> streams = null;
                    if ((_retrieveMode & RetrieveMode.Streams) == RetrieveMode.Streams)
                    {
                        streams = new List<Stream>();
                    }

                    Node newNode;
                    if (!ProcessMftRecord(
                            buffer + (nodeIndex - BlockStart) * _diskInfo.BytesPerMftRecord,
                            _diskInfo.BytesPerMftRecord,
                            nodeIndex,
                            out newNode,
                            streams,
                            false))
                    { continue; }

                    nodes[nodeIndex] = newNode;

                    if (streams != null)
                    {
                        _streams[nodeIndex] = streams.ToArray();
                    }
                    if (cancelToken.IsCancellationRequested)
                    {
                        break;
                    }
                }

                stopwatch.Stop();

                Trace.WriteLine(
                    string.Format(
                        "{0:F3} MB of volume metadata has been read in {1:F3} s at {2:F3} MB/s",
                        (float)totalBytesRead / (1024 * 1024),
                        (float)stopwatch.Elapsed.TotalSeconds,
                        ((float)totalBytesRead / (1024 * 1024)) / stopwatch.Elapsed.TotalSeconds
                    )
                );

                return nodes;
            }
        }

        #endregion
    }
}
